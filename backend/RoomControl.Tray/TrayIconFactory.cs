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
    internal static class TrayIconFactory
    {
        private static readonly Dictionary<PlatformState, System.Windows.Media.ImageSource> Cache = new Dictionary<PlatformState, System.Windows.Media.ImageSource>();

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

        private static System.Windows.Media.ImageSource CreateStatusIcon(PlatformState state)
        {
            // 通知区域图标尺寸随系统 DPI 变化（100% 为 16px，150% 为 24px，200% 为 32px）。
            var size = Math.Max(16, (int)System.Windows.Forms.SystemInformation.SmallIconSize.Width);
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

        private static System.Windows.Media.ImageSource IconToImageSource(Icon icon)
        {
            using var bitmap = icon.ToBitmap();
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

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);
    }
}
