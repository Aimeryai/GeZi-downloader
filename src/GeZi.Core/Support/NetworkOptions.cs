// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Net;

namespace GeZi.Core.Support
{
    /// <summary>出站连接的网络开关（进程级，静态）。</summary>
    public static class NetworkOptions
    {
        private static volatile bool _useSystemProxy;

        /// <summary>是否跟随 Windows 系统代理（WinINET 设置，含 PAC 脚本）。</summary>
        public static bool UseSystemProxy
        {
            get { return _useSystemProxy; }
            set
            {
                _useSystemProxy = value;
                ApplyGlobal();
            }
        }

        /// <summary>显式直连用的代理对象： 恒 true，等价于"不走代理"。</summary>
        private sealed class DirectProxy : IWebProxy
        {
            public static readonly DirectProxy Instance = new DirectProxy();

            public ICredentials Credentials { get; set; }

            public Uri GetProxy(Uri destination)
            {
                return destination;
            }

            public bool IsBypassed(Uri host)
            {
                return true;
            }
        }

        /// <summary>按当前开关解析出应使用的代理对象（直连时返回 ）。</summary>
        private static IWebProxy ResolveProxy()
        {
            if (!_useSystemProxy)
                return DirectProxy.Instance;

            try
            {
                var proxy = WebRequest.GetSystemWebProxy();
                if (proxy == null)
                    return DirectProxy.Instance;

                // 系统代理可能要身份验证（企业环境常见）。DefaultCredentials 会在
                // 需要时带上当前 Windows 凭据，不需要时也不会有副作用。
                try { proxy.Credentials = CredentialCache.DefaultCredentials; }
                catch { /* 某些代理实现不允许设置，忽略即可 */ }

                return proxy;
            }
            catch
            {
                // 取系统代理失败 → 退回直连，绝不让设置项把程序变成不可用。
                return DirectProxy.Instance;
            }
        }

        /// <summary>把当前开关应用到**进程级**默认代理（）。</summary>
        public static void ApplyGlobal()
        {
            try
            {
                WebRequest.DefaultWebProxy = ResolveProxy();
            }
            catch
            {
                // 绝不让代理配置把程序变成不可用。
                try { WebRequest.DefaultWebProxy = DirectProxy.Instance; } catch { }
            }
        }

        /// <summary>按当前开关给 配置代理。</summary>
        public static void ApplyTo(HttpWebRequest request)
        {
            if (request == null)
                return;

            try
            {
                request.Proxy = ResolveProxy();
            }
            catch
            {
                // 绝不让代理配置把下载变成不可用。
                try { request.Proxy = DirectProxy.Instance; } catch { }
            }
        }

        /// <summary>按当前开关给 handler 配置代理。</summary>
        public static void ApplyTo(System.Net.Http.HttpClientHandler handler)
        {
            if (handler == null)
                return;

            if (!_useSystemProxy)
            {
                // 保持既有行为：不读系统代理。
                handler.Proxy = null;
                handler.UseProxy = false;
                return;
            }

            try
            {
                var proxy = WebRequest.GetSystemWebProxy();
                if (proxy == null)
                {
                    handler.Proxy = null;
                    handler.UseProxy = false;
                    return;
                }

                // 系统代理可能要身份验证（企业环境常见）。DefaultCredentials 会在
                // 需要时带上当前 Windows 凭据，不需要时也不会有副作用。
                try { proxy.Credentials = CredentialCache.DefaultCredentials; }
                catch { /* 某些代理实现不允许设置，忽略即可 */ }

                handler.Proxy = proxy;
                handler.UseProxy = true;
            }
            catch
            {
                // 取系统代理失败 → 退回直连，绝不让设置项把程序变成不可用。
                handler.Proxy = null;
                handler.UseProxy = false;
            }
        }
    }
}
