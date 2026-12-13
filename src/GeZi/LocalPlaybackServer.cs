// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace GeZi
{
    /// <summary>
    /// 边下边看用的**本地流代理**（F 方案）。
    ///
    /// <para>
    /// 为什么需要它：播放器直接用文件路径打开一个「还没下完」的文件时，会读到预分配留下的零填充
    /// 空洞，于是「能播几秒就卡死」或者干脆报错退出。而这个问题的本质不是文件坏了，
    /// 是**播放器无法等待**。
    /// </para>
    /// <para>
    /// 这里起一个只绑 <c>127.0.0.1</c> 的 HTTP 服务：播放器请求 <c>http://127.0.0.1:端口/play/令牌</c>，
    /// 读到还没下载到的位置时**挂住等待**（每 50ms 问一次引擎），下载追上就继续吐数据。
    /// 播放器看到的是标准的 206 分片响应，表现是「缓冲中」，不会退出。
    /// </para>
    /// <para>
    /// 🚨 2026-12-13 修「VLC 一直在加载」，两个致命问题：
    /// <list type="number">
    /// <item>原来**所有请求都在这一个线程里串行处理**。播放器打开文件时至少并发两个连接
    ///   （一个读数据流、一个跳末尾读索引），第二个请求要等第一个响应**整个**写完 ——
    ///   而第一个可能是 <c>bytes=0-</c>（几个 GB），于是永远打不开。现在每个请求一个线程。</item>
    /// <item>「能不能读」原来问的是「从 0 开始的连续前缀」，而索引就在文件末尾，
    ///   永远落在前缀之外 → 每个请求死等 60 秒再被断 → 表现为无限「正在打开」。
    ///   现在由引擎按**分片**回答（<c>IsRangeDownloaded</c>）。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 好处：**下载引擎不需要为播放改调度顺序** —— 唯一的例外是「播放器正在读、但还没下完」
    /// 的那一片会被提到队首（<c>onNeed</c>），否则等＝白等。
    /// </para>
    /// </summary>
    internal static class LocalPlaybackServer
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Entry> Routes =
            new Dictionary<string, Entry>(StringComparer.Ordinal);

        private static HttpListener _listener;
        private static int _port;

        /// <summary>一次响应里最长连续等待下载的秒数（读到数据就重置）。</summary>
        private const int WaitSeconds = 60;

        private sealed class Entry
        {
            public string FilePath;
            /// <summary>[start, endInclusive] 这段数据现在能不能读。</summary>
            public Func<long, long, bool> IsReadable;
            /// <summary>文件是否已经下完（下完了就不必再等）。</summary>
            public Func<bool> IsFinished;
            /// <summary>播放器要读这段但还没下完：请把那一片提到队首。</summary>
            public Action<long, long> OnNeed;
            /// <summary>日志出口（可为 null）。</summary>
            public Action<string> Log;
            /// <summary>上次调用 OnNeed 的时刻（TickCount），用来节流。</summary>
            public int NeedAtTicks;
        }

        /// <summary>
        /// 注册一个文件并返回可供播放器打开的 URL。失败返回 null（调用方退回按文件路径打开）。
        /// </summary>
        public static string Register(string filePath,
            Func<long, long, bool> isReadable,
            Func<bool> isFinished,
            Action<long, long> onNeed,
            Action<string> log)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return null;

            try
            {
                EnsureStarted();
            }
            catch
            {
                return null;
            }

            string token = Guid.NewGuid().ToString("N");
            lock (Gate)
            {
                Routes[token] = new Entry
                {
                    FilePath = filePath,
                    IsReadable = isReadable,
                    IsFinished = isFinished,
                    OnNeed = onNeed,
                    Log = log,
                };
            }
            return "http://127.0.0.1:" + _port + "/play/" + token;
        }

        private static void EnsureStarted()
        {
            lock (Gate)
            {
                if (_listener != null)
                    return;

                int port = FindFreePort();
                var listener = new HttpListener();
                listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
                listener.IgnoreWriteExceptions = true;
                listener.Start();

                _listener = listener;
                _port = port;

                var thread = new Thread(() => Loop(listener)) { IsBackground = true, Name = "GeZi-PlaybackProxy" };
                thread.Start();
            }
        }

        private static int FindFreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            try
            {
                return ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            finally
            {
                probe.Stop();
            }
        }

        /// <summary>
        /// 只负责「取连接」，处理交给线程池 —— 一个请求卡在等待上不能拖住别的请求。
        /// </summary>
        private static void Loop(HttpListener listener)
        {
            while (true)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = listener.GetContext();
                }
                catch
                {
                    return;   // 监听器已关闭：正常退出
                }

                HttpListenerContext captured = ctx;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        Handle(captured);
                    }
                    catch
                    {
                        try { captured.Response.Abort(); } catch { }
                    }
                });
            }
        }

        private static string ContentTypeFor(string path)
        {
            string ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext))
                return "application/octet-stream";
            switch (ext.ToLowerInvariant())
            {
                case ".mp4":
                case ".m4v": return "video/mp4";
                case ".mkv": return "video/x-matroska";
                case ".webm": return "video/webm";
                case ".mov": return "video/quicktime";
                case ".avi": return "video/x-msvideo";
                case ".wmv": return "video/x-ms-wmv";
                case ".flv": return "video/x-flv";
                case ".ts": return "video/mp2t";
                case ".mp3": return "audio/mpeg";
                case ".flac": return "audio/flac";
                case ".m4a": return "audio/mp4";
                case ".aac": return "audio/aac";
                default: return "application/octet-stream";
            }
        }

        private static void Handle(HttpListenerContext ctx)
        {
            string raw = ctx.Request.Url.AbsolutePath;
            const string prefix = "/play/";
            if (!raw.StartsWith(prefix, StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            string token = raw.Substring(prefix.Length);
            Entry entry;
            lock (Gate)
            {
                Routes.TryGetValue(token, out entry);
            }
            if (entry == null)
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            long total;
            try
            {
                total = new FileInfo(entry.FilePath).Length;
            }
            catch
            {
                ctx.Response.StatusCode = 500;
                ctx.Response.Close();
                return;
            }

            long start = 0;
            long end = total - 1;
            bool partial = false;
            string rangeHeader = ctx.Request.Headers["Range"];

            if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                string spec = rangeHeader.Substring(6).Trim();
                int dash = spec.IndexOf('-');
                if (dash >= 0)
                {
                    string a = spec.Substring(0, dash).Trim();
                    string b = spec.Substring(dash + 1).Trim();
                    if (a.Length == 0)
                    {
                        // bytes=-N：最后 N 字节
                        long n;
                        if (long.TryParse(b, out n) && n > 0)
                        {
                            start = Math.Max(0, total - n);
                            partial = true;
                        }
                    }
                    else
                    {
                        long s;
                        if (long.TryParse(a, out s))
                        {
                            start = s;
                            partial = true;
                            long e;
                            if (b.Length > 0 && long.TryParse(b, out e) && e >= s)
                                end = e;
                        }
                    }
                }
            }

            if (start < 0) start = 0;
            if (end >= total) end = total - 1;
            if (start > end || total <= 0)
            {
                ctx.Response.StatusCode = 416;
                try { ctx.Response.AddHeader("Content-Range", "bytes */" + total); } catch { }
                ctx.Response.Close();
                return;
            }

            if (entry.Log != null)
                entry.Log("边下边看代理：请求 Range " + (string.IsNullOrEmpty(rangeHeader) ? "(无)" : rangeHeader)
                    + " → " + start + "-" + end + "/" + total);

            var resp = ctx.Response;
            resp.StatusCode = partial ? 206 : 200;
            resp.ContentType = ContentTypeFor(entry.FilePath);
            try
            {
                resp.AddHeader("Accept-Ranges", "bytes");
                if (partial)
                    resp.AddHeader("Content-Range", "bytes " + start + "-" + end + "/" + total);
            }
            catch { }
            resp.ContentLength64 = end - start + 1;

            FileStream fs = null;
            try
            {
                fs = new FileStream(entry.FilePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);

                long pos = start;
                var buffer = new byte[64 * 1024];
                var stream = resp.OutputStream;
                var deadline = DateTime.UtcNow.AddSeconds(WaitSeconds);
                bool reportedWait = false;

                while (pos <= end)
                {
                    int want = (int)Math.Min(buffer.Length, end - pos + 1);

                    // 还没下载到这一段：等下载追上（播放器表现为「缓冲中」）。
                    while (!entry.IsReadable(pos, pos + want - 1))
                    {
                        if (entry.IsFinished != null && entry.IsFinished())
                            throw new IOException("文件已结束但数据缺失");

                        // 请引擎把播放器要的这一片提到队首 —— 否则「等」等于白等。
                        if (entry.OnNeed != null)
                        {
                            int now = Environment.TickCount;
                            if (now - entry.NeedAtTicks > 500 || now < entry.NeedAtTicks)
                            {
                                entry.NeedAtTicks = now;
                                entry.OnNeed(pos, pos + want - 1);
                                if (!reportedWait && entry.Log != null)
                                {
                                    reportedWait = true;
                                    entry.Log("边下边看代理：等待下载到 " + pos + "，已请求优先补齐该片");
                                }
                            }
                        }

                        if (DateTime.UtcNow > deadline)
                        {
                            if (entry.Log != null)
                                entry.Log("边下边看代理：等待 " + WaitSeconds + " 秒仍未下到 " + pos + "，断开让播放器重试");
                            throw new IOException("等待下载超时");
                        }
                        Thread.Sleep(50);
                    }

                    // 只要数据在流动就重置超时：慢速但不断流的场景不该被掐断。
                    deadline = DateTime.UtcNow.AddSeconds(WaitSeconds);

                    fs.Seek(pos, SeekOrigin.Begin);
                    int read = fs.Read(buffer, 0, want);
                    if (read <= 0)
                        break;

                    stream.Write(buffer, 0, read);
                    stream.Flush();
                    pos += read;
                }
            }
            catch
            {
                try { ctx.Response.Abort(); } catch { }
                return;
            }
            finally
            {
                if (fs != null)
                {
                    try { fs.Dispose(); } catch { }
                }
            }

            try { resp.Close(); } catch { }
        }
    }
}
