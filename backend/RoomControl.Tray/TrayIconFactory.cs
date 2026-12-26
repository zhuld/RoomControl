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
    /// <summary>创建并配置Tray Icon Factory所需的实例。</summary>
    internal static class TrayIconFactory
    {
        private static readonly Dictionary<PlatformState, System.Windows.Media.ImageSource> Cache = new Dictionary<PlatformState, System.Windows.Media.ImageSource>();

        /// <summary>获取Get。</summary>
        public static System.Windows.Media.ImageSource Get(PlatformState state)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(state, out var icon))
                {
                    // icon：保存icon值。
                    return icon;
                }

                icon = CreateStatusIcon(state);
                Cache[state] = icon;
                // icon：保存icon值。
                return icon;
            }
        }

        /// <summary>释放All。</summary>
        public static void DisposeAll()
        {
            lock (Cache)
            {
                // image：当前循环迭代出的元素。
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

        /// <summary>创建Status Icon。</summary>
        private static System.Windows.Media.ImageSource CreateStatusIcon(PlatformState state)
        {
            // 通知区域图标尺寸随系统 DPI 变化（100% 为 16px，150% 为 24px，200% 为 32px）。
            var size = Math.Max(16, (int)System.Windows.Forms.SystemInformation.SmallIconSize.Width);
            // badgeSize：保存badge Size值。
            var badgeSize = Math.Max(6, (int)Math.Round(size * 14f / 32f));
            // badgeOffset：保存badge Offset值。
            var badgeOffset = size - badgeSize - 1;
            // borderWidth：保存border Width值。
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

                // badgeColor：保存badge Color值。
                var badgeColor = GetBadgeColor(state);
                using (var brush = new SolidBrush(badgeColor))
                using (var border = new Pen(Color.White, borderWidth))
                {
                    graphics.FillEllipse(brush, (float)badgeOffset, (float)badgeOffset, badgeSize, badgeSize);
                    graphics.DrawEllipse(border, (float)badgeOffset, (float)badgeOffset, badgeSize, badgeSize);
                }

                // hIcon：保存h Icon值。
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

        /// <summary>加载Base Icon。</summary>
        private static Icon LoadBaseIcon()
        {
            try
            {
                // assembly：保存assembly值。
                var assembly = Assembly.GetExecutingAssembly();
                using (var stream = assembly.GetManifestResourceStream("RoomControl.Tray.TrayIcon.ico"))
                {
                    if (stream != null)
                    {
                        return new Icon(stream, 32, 32);
                    }
                }
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Warn("无法加载内嵌托盘图标：" + ex.Message);
            }

            return (Icon)SystemIcons.Application.Clone();
        }

        /// <summary>将图标句柄转换为可绑定的 WPF 图像源。</summary>
        private static System.Windows.Media.ImageSource IconToImageSource(Icon icon)
        {
            // bitmap：保存bitmap值。
            using var bitmap = icon.ToBitmap();
            // hBitmap：保存h Bitmap值。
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

        /// <summary>获取Badge Color。</summary>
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

        /// <summary>执行Destroy Icon的具体处理。</summary>
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);

        /// <summary>执行删除Object处理。</summary>
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);
    }
}
