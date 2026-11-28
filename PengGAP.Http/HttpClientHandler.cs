using PengGAP.Configuration;
using PengGAP.DomainResolve;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace PengGAP.Http
{
    /// <summary>
    /// HttpClientHandler
    /// </summary> 
    class HttpClientHandler : DelegatingHandler
    {
        private readonly DomainConfig domainConfig;
        private readonly IDomainResolver domainResolver;
        private readonly ILogger? logger;
        private readonly TimeSpan connectTimeout = TimeSpan.FromSeconds(10d);

        /// <summary>
        /// HttpClientHandler
        /// </summary>
        /// <param name="domainConfig"></param>
        /// <param name="domainResolver"></param> 
        /// <param name="logger">可选的诊断日志，未提供时不记录证书拒绝信息</param>
        public HttpClientHandler(DomainConfig domainConfig, IDomainResolver domainResolver, ILogger? logger = null)
        {
            this.domainConfig = domainConfig;
            this.domainResolver = domainResolver;
            this.logger = logger;
            this.InnerHandler = this.CreateSocketsHttpHandler();
        }

        /// <summary>
        /// 发送请求
        /// </summary>
        /// <param name="request"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri;
            if (uri == null)
            {
                throw new PengGAPException("必须指定请求的URI");
            }

            // 请求上下文信息
            var isHttps = uri.Scheme == Uri.UriSchemeHttps;
            var tlsSniValue = this.domainConfig.GetTlsSniPattern().WithDomain(uri.Host).WithRandom();
            request.SetRequestContext(new RequestContext(isHttps, tlsSniValue));

            // 设置请求头host（必须保留非默认端口），修改协议为http
            request.Headers.Host = uri.Authority;
            request.RequestUri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttp }.Uri;

            if (this.domainConfig.Timeout != null)
            {
                using var timeoutTokenSource = new CancellationTokenSource(this.domainConfig.Timeout.Value);
                using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutTokenSource.Token);
                return await base.SendAsync(request, linkedTokenSource.Token);
            }
            return await base.SendAsync(request, cancellationToken);
        }

        /// <summary>
        /// 创建转发代理的httpHandler
        /// </summary>
        /// <returns></returns>
        private SocketsHttpHandler CreateSocketsHttpHandler()
        {
            return new SocketsHttpHandler
            {
                Proxy = null,
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectCallback = this.ConnectCallback
            };
        }

        /// <summary>
        /// 连接回调
        /// </summary>
        /// <param name="context"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async ValueTask<Stream> ConnectCallback(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
        {
            var innerExceptions = new List<Exception>();
            var ipEndPoints = this.GetIPEndPointsAsync(context.DnsEndPoint, cancellationToken);

            await foreach (var ipEndPoint in ipEndPoints)
            {
                try
                {
                    using var timeoutTokenSource = new CancellationTokenSource(this.connectTimeout);
                    using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(timeoutTokenSource.Token, cancellationToken);
                    return await this.ConnectAsync(context, ipEndPoint, linkedTokenSource.Token);
                }
                catch (OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    innerExceptions.Add(new HttpConnectTimeoutException(ipEndPoint.Address));
                }
                catch (Exception ex)
                {
                    innerExceptions.Add(ex);
                }
            }

            throw new AggregateException("找不到任何可成功连接的IP", innerExceptions);
        }

        /// <summary>
        /// 建立连接
        /// </summary>
        /// <param name="context"></param>
        /// <param name="ipEndPoint"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, IPEndPoint ipEndPoint, CancellationToken cancellationToken)
        {
            var socket = new Socket(ipEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(ipEndPoint, cancellationToken);
            }
            catch (Exception)
            {
                // 连接失败必须显式释放，否则每个失败的候选 IP 都会漏一个 socket
                socket.Dispose();
                throw;
            }

            var stream = new NetworkStream(socket, ownsSocket: true);

            var requestContext = context.InitialRequestMessage.GetRequestContext();
            if (requestContext.IsHttps == false)
            {
                return stream;
            }

            var tlsSniValue = requestContext.TlsSniValue.WithIPAddress(ipEndPoint.Address);
            var sslStream = new SslStream(stream, leaveInnerStreamOpen: false);
            try
            {
                await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = tlsSniValue.Value,
                    RemoteCertificateValidationCallback = ValidateServerCertificate
                }, cancellationToken);

                return sslStream;
            }
            catch (Exception)
            {
                // 握手失败要显式释放：SslStream 会连带关闭内层 NetworkStream 与 socket，
                // 否则只能等终结器回收
                await sslStream.DisposeAsync();
                throw;
            }

            // 验证证书有效性
            bool ValidateServerCertificate(object sender, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
            {
                if (errors == SslPolicyErrors.None)
                {
                    return true;
                }

                // 只放宽"纯粹的名称不匹配"：若同时含链校验错误（自签名/过期/签名无效），
                // 说明对端证书本身不可信，必须拒绝；否则 TlsIgnoreNameMismatch 会把链错误一并放过
                if (errors == SslPolicyErrors.RemoteCertificateNameMismatch)
                {
                    if (this.domainConfig.TlsIgnoreNameMismatch == true)
                    {
                        return true;
                    }

                    var domain = context.DnsEndPoint.Host;
                    var dnsNames = ReadDnsNames(cert);
                    if (dnsNames.Any(dns => IsMatch(dns, domain)) == true)
                    {
                        return true;
                    }

                    this.LogCertificateRejected(context, ipEndPoint, tlsSniValue, errors, "san-not-match", cert, chain);
                    return false;
                }

                // 其余情况（仅链校验失败，或链校验失败 + 名称不匹配）：TlsIgnoreNameMismatch 无法放行
                var reason = errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) == true ? "chain-error" : "not-name-mismatch";
                this.LogCertificateRejected(context, ipEndPoint, tlsSniValue, errors, reason, cert, chain);
                return false;
            }
        }

        /// <summary>
        /// 记录证书被拒绝的完整诊断信息
        /// 用于定位到底是名称不匹配、链校验失败还是其它原因
        /// </summary>
        /// <param name="context"></param>
        /// <param name="ipEndPoint"></param>
        /// <param name="tlsSniValue"></param>
        /// <param name="errors"></param>
        /// <param name="reason"></param>
        /// <param name="cert"></param>
        /// <param name="chain"></param>
        private void LogCertificateRejected(
            SocketsHttpConnectionContext context,
            IPEndPoint ipEndPoint,
            TlsSniPattern tlsSniValue,
            SslPolicyErrors errors,
            string reason,
            X509Certificate? cert,
            X509Chain? chain)
        {
            var logger = this.logger;
            if (logger == null)
            {
                return;
            }

            try
            {
                var subject = cert == null ? "(null)" : cert.Subject;
                var san = cert == null ? string.Empty : string.Join(",", ReadDnsNames(cert));
                var chainStatus = "(null)";
                if (chain != null)
                {
                    var items = new List<string>();
                    foreach (var item in chain.ChainStatus)
                    {
                        items.Add($"{item.Status}={item.StatusInformation?.Trim()}");
                    }
                    chainStatus = string.Join("; ", items);
                }

                logger.LogWarning(
                    $"证书校验失败 host={context.DnsEndPoint.Host} ip={ipEndPoint.Address} sni=[{tlsSniValue}] " +
                    $"errors={errors} reason={reason} ignoreNameMismatch={this.domainConfig.TlsIgnoreNameMismatch} " +
                    $"tlsSni={this.domainConfig.TlsSni} subject={subject} san=[{san}] chain=[{chainStatus}]");
            }
            catch (Exception)
            {
                // 诊断本身不能影响主流程
            }
        }

        /// <summary>
        /// 解析为IPEndPoint
        /// </summary>
        /// <param name="dnsEndPoint"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async IAsyncEnumerable<IPEndPoint> GetIPEndPointsAsync(DnsEndPoint dnsEndPoint, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (IPAddress.TryParse(dnsEndPoint.Host, out var address))
            {
                yield return new IPEndPoint(address, dnsEndPoint.Port);
            }
            else
            {
                if (this.domainConfig.IPAddress != null)
                {
                    yield return new IPEndPoint(this.domainConfig.IPAddress, dnsEndPoint.Port);
                }

                await foreach (var item in this.domainResolver.ResolveAsync(dnsEndPoint, cancellationToken))
                {
                    yield return new IPEndPoint(item, dnsEndPoint.Port);
                }
            }
        }

        /// <summary>
        /// 读取使用的DNS名称
        /// </summary>
        /// <param name="cert"></param>
        /// <returns></returns>
        private static IList<string> ReadDnsNames(X509Certificate? cert)
        {
            if (cert is X509Certificate2 x509)
            {
                var extension = x509.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
                if (extension != null)
                {
                    // 立即物化：EnumerateDnsNames 是延迟查询，依赖 cert 实例仍然存活，
                    // 跨作用域复用会被枚举到不同结果
                    return extension.EnumerateDnsNames().ToList();
                }
            }
            return Array.Empty<string>();
        }

        /// <summary>
        /// 比较域名
        /// </summary>
        /// <param name="dnsName"></param>
        /// <param name="domain"></param>
        /// <returns></returns>
        private static bool IsMatch(string dnsName, string? domain)
        {
            if (string.IsNullOrEmpty(domain) == true || string.IsNullOrEmpty(dnsName) == true)
            {
                return false;
            }

            // 主机名大小写不敏感，比较必须显式指定序数规则，避免受当前文化影响
            if (string.Equals(dnsName, domain, StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }

            // 通配符必须形如 "*.example.com"：
            // 至少 3 个字符、且以 "*." 开头，否则 SAN 写 "*" 会退化成空前缀而匹配任意域名
            if (dnsName.Length <= 2 || dnsName[0] != '*' || dnsName[1] != '.')
            {
                return false;
            }

            return domain.EndsWith(dnsName.Substring(1), StringComparison.OrdinalIgnoreCase);
        }
    }
}
