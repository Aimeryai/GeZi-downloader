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
using System.Windows.Interop;
using System.Runtime.InteropServices;

namespace GeZi
{
    /// <summary>
    /// 交给 libvlc 渲染的原生子窗口（WPF 里的 Win32 子窗口宿主）。
    ///
    /// <para>
    /// VLC 需要一个真实的 HWND 才能输出画面（<c>libvlc_media_player_set_hwnd</c>）。
    /// WPF 的 <see cref="HwndHost"/> 正好提供「在 WPF 布局里嵌一块原生窗口」的能力 ——
    /// 尺寸由 WPF 布局驱动，画面由 VLC 填满，两层不打架。
    /// </para>
    /// <para>
    /// 用 <c>static</c> 窗口类：系统自带的、零依赖、没有小子类要管理；VLC 会自己涂满整个客户区。
    /// </para>
    /// </summary>
    internal sealed class VideoHost : HwndHost
    {
        private const int WS_CHILD = 0x40000000;
        private const int WS_VISIBLE = 0x10000000;
        private const int WS_CLIPCHILDREN = 0x02000000;
        private const int WS_CLIPSIBLINGS = 0x04000000;

        private IntPtr _hwnd;

        /// <summary>原生窗口句柄（VLC 的渲染目标）。构建完成前是 <see cref="IntPtr.Zero"/>。</summary>
        public IntPtr Hwnd
        {
            get { return _hwnd; }
        }

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            _hwnd = CreateWindowEx(
                0, "static", string.Empty,
                WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
                0, 0, Math.Max(1, (int)ActualWidth), Math.Max(1, (int)ActualHeight),
                hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            return new HandleRef(this, _hwnd);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(
            int exStyle, string className, string windowName, int style,
            int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr hwnd);
    }
}
