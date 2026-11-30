using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RoomControl.Tray
{
    internal static class TrayIconFactory
    {
        private static readonly Dictionary<PlatformState, Icon> Cache = new Dictionary<PlatformState, Icon>();
        private static Icon? _baseIcon;
        private static bool _initialized;

        public static Icon BaseIcon
        {
            get
            {
                EnsureInitialized();
                return _baseIcon ?? SystemIcons.Application;
            }
        }

        public static Icon Get(PlatformState state)
        {
            EnsureInitialized();
            lock (Cache)
            {
                Icon? icon;
                if (Cache.TryGetValue(state, out icon))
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
                foreach (var icon in Cache.Values)
                {
                    icon.Dispose();
                }

                Cache.Clear();
                if (_baseIcon != null)
                {
                    _baseIcon.Dispose();
                    _baseIcon = null;
                }

                _initialized = false;
            }
        }

        private static void EnsureInitialized()
        {
            lock (Cache)
            {
                if (_initialized)
                {
                    return;
                }

                _baseIcon = LoadBaseIcon();
                _initialized = true;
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

        private static Icon CreateStatusIcon(PlatformState state)
        {
            // 通知区域图标尺寸随系统 DPI 变化（100% 为 16px，150% 为 24px，200% 为 32px）。
            var size = Math.Max(16, SystemInformation.SmallIconSize.Width);
            var badgeSize = Math.Max(6, (int)Math.Round(size * 14f / 32f));
            var badgeOffset = size - badgeSize - 1;
            var borderWidth = Math.Max(1f, size / 16f);

            using (var bitmap = new Bitmap(size, size))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.Clear(Color.Transparent);

                using (var baseBitmap = BaseIcon.ToBitmap())
                {
                    graphics.DrawImage(baseBitmap, 0, 0, size, size);
                }

                var badgeColor = GetBadgeColor(state);
                using (var brush = new SolidBrush(badgeColor))
                using (var border = new Pen(Color.White, borderWidth))
                {
                    graphics.FillEllipse(brush, badgeOffset, badgeOffset, badgeSize, badgeSize);
                    graphics.DrawEllipse(border, badgeOffset, badgeOffset, badgeSize, badgeSize);
                }

                var handle = bitmap.GetHicon();
                try
                {
                    using (var icon = Icon.FromHandle(handle))
                    {
                        return (Icon)icon.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(handle);
                }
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
    }
}
