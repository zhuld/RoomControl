using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace RoomControl.Tray
{
    /// <summary>按平台状态生成并缓存带彩色角标的托盘图标。</summary>
    /// <remarks>图标按系统小图标尺寸动态绘制以适配高 DPI；生成过程中创建的 GDI 句柄会立即释放，缓存保留可跨线程使用的 WPF 图像源。</remarks>
    internal static class TrayIconFactory
    {
        /// <summary>各状态对应的图标缓存，访问受 <c>Cache</c> 自身锁保护。</summary>
        private static readonly Dictionary<PlatformState, System.Windows.Media.ImageSource> Cache = new Dictionary<PlatformState, System.Windows.Media.ImageSource>();

        /// <summary>获取指定状态的托盘图标；首次请求时绘制并缓存。</summary>
        /// <param name="state">平台运行状态，决定角标颜色。</param>
        public static System.Windows.Media.ImageSource Get(PlatformState state)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(state, out var icon))
                {
                    return icon;
                }

                icon = CreateStatusIcon(state);
                Cache[state] = icon;
                return icon;
            }
        }

        /// <summary>清空图标缓存并释放其引用（退出或重新加载资源时调用）。</summary>
        public static void DisposeAll()
        {
            lock (Cache)
            {
                foreach (var image in Cache.Values)
                {
                    if (image is BitmapSource bs && bs.CanFreeze)
                    {
                        bs.Freeze();
                    }
                }
                Cache.Clear();
            }
        }

        /// <summary>以嵌入的基础图标为底，在右下角绘制白色描边的状态色圆形角标并转换为 WPF 图像源。</summary>
        private static System.Windows.Media.ImageSource CreateStatusIcon(PlatformState state)
        {
            // 通知区域图标尺寸随系统 DPI 变化（100% 为 16px，150% 为 24px，200% 为 32px）。
            var size = Math.Max(16, (int)System.Windows.Forms.SystemInformation.SmallIconSize.Width);
            // 角标尺寸、位置与描边宽度按图标尺寸等比缩放，保证不同 DPI 下比例一致。
            var badgeSize = Math.Max(6, (int)Math.Round(size * 14f / 32f));
            var badgeOffset = size - badgeSize - 1;
            var borderWidth = Math.Max(1f, size / 16f);

            using (var baseIcon = LoadBaseIcon())
            using (var bitmap = new Bitmap((int)size, (int)size))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.Clear(Color.Transparent);

                using (var baseBitmap = baseIcon.ToBitmap())
                {
                    graphics.DrawImage(baseBitmap, 0, 0, (int)size, (int)size);
                }

                var badgeColor = GetBadgeColor(state);
                using (var brush = new SolidBrush(badgeColor))
                using (var border = new Pen(Color.White, borderWidth))
                {
                    graphics.FillEllipse(brush, (float)badgeOffset, (float)badgeOffset, badgeSize, badgeSize);
                    graphics.DrawEllipse(border, (float)badgeOffset, (float)badgeOffset, badgeSize, badgeSize);
                }

                // GetHicon 返回的句柄与 Icon.FromHandle 包装均需显式释放，否则每次缓存生成都会泄漏 GDI 资源。
                var hIcon = bitmap.GetHicon();
                try
                {
                    using (var icon = Icon.FromHandle(hIcon))
                    {
                        return IconToImageSource(icon);
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        /// <summary>加载内嵌的 <c>TrayIcon.ico</c> 资源作为基础图标；失败时退回系统默认应用程序图标。</summary>
        private static Icon LoadBaseIcon()
        {
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                using (var stream = assembly.GetManifestResourceStream("RoomControl.Tray.TrayIcon.ico"))
                {
                    if (stream != null)
                    {
                        return new Icon(stream, 32, 32);
                    }
                }
            }
            catch (Exception ex)
            {
                TrayLog.Warn("无法加载内嵌托盘图标：" + ex.Message);
            }

            return (Icon)SystemIcons.Application.Clone();
        }

        /// <summary>将图标转换为可绑定到托盘控件的 WPF 图像源，并释放中间 GDI 位图句柄。</summary>
        private static System.Windows.Media.ImageSource IconToImageSource(Icon icon)
        {
            using var bitmap = icon.ToBitmap();
            // GetHbitmap 申请 GDI 句柄，CreateBitmapSourceFromHBitmap 会复制像素，因此随后必须 DeleteObject。
            var hBitmap = bitmap.GetHbitmap();
            try
            {
                return Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }

        /// <summary>返回状态角标颜色：运行绿色、启动中黄色、异常/错误红色，其余（停止/未配置）灰色。</summary>
        private static Color GetBadgeColor(PlatformState state)
        {
            switch (state)
            {
                case PlatformState.Running:
                    return Color.FromArgb(46, 204, 113);
                case PlatformState.Starting:
                    return Color.FromArgb(241, 196, 15);
                case PlatformState.Unhealthy:
                case PlatformState.Error:
                    return Color.FromArgb(231, 76, 60);
                default:
                    return Color.FromArgb(149, 165, 166);
            }
        }

        /// <summary>释放由 <see cref="Bitmap.GetHicon"/> 创建的图标句柄。</summary>
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);

        /// <summary>释放 GDI 位图、画刷等对象句柄。</summary>
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);
    }
}
