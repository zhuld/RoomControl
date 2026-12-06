using System;
using System.IO;
using System.Reflection;

namespace RoomControl.Tray
{
    internal static class TrayConstants
    {
        public const string SingleInstanceMutexName = @"Local\RoomControl.Tray";
        public const string ActivatePipeName = "RoomControl.Tray.Activate";
        public const string TrayDisplayName = "RoomControl 管理器";
        public const string AutoStartRegistryValueName = "RoomControl.Tray";
        public const string AutoStartRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string DefaultAdminUser = "admin";
        public const int DefaultPort = 5000;
        public const string DefaultListenHost = "0.0.0.0";
        public const string ApiDllFileName = "RoomControl.Api.dll";
        public const string ApiExeFileName = "RoomControl.Api.exe";
        public const string TrayExeFileName = "RoomControl.Tray.exe";
        public const string DatabaseFileName = "roomcontrol.db";
        public const string StartScriptFileName = "Start-RoomControl.ps1";
        public const string ApiOutLogFileName = "api-out.log";
        public const string ApiErrorLogFileName = "api-error.log";
        public const string DotnetCommand = "dotnet";
        public const string DotnetProcessName = "dotnet.exe";
        public const string TaskkillFileName = "taskkill.exe";

        public static string ExeDirectory
        {
            get
            {
                var location = Assembly.GetExecutingAssembly().Location;
                var directory = Path.GetDirectoryName(location);
                return string.IsNullOrEmpty(directory)
                    ? AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\')
                    : directory.TrimEnd('\\');
            }
        }

        public static string LocalConfigPath
        {
            get
            {
                return System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "RoomControl",
                    "launcher.json");
            }
        }

        public static string MachineConfigPath
        {
            get
            {
                return System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "RoomControl",
                    "launcher.json");
            }
        }

        public static string DefaultDataDirectory
        {
            get
            {
                return System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "RoomControl");
            }
        }
    }

    internal sealed class TrayLaunchOptions
    {
        public bool AutoStart { get; private set; }
        public bool StartPlatform { get; private set; }
        public bool OpenSettings { get; private set; }
        public string? ConfigPath { get; private set; }

        public static TrayLaunchOptions Parse(string[] args)
        {
            var options = new TrayLaunchOptions();
            for (var index = 0; index < args.Length; index++)
            {
                var arg = args[index];
                if (string.Equals(arg, "--autostart", StringComparison.OrdinalIgnoreCase))
                {
                    options.AutoStart = true;
                }
                else if (string.Equals(arg, "--start", StringComparison.OrdinalIgnoreCase))
                {
                    options.StartPlatform = true;
                }
                else if (string.Equals(arg, "--settings", StringComparison.OrdinalIgnoreCase))
                {
                    options.OpenSettings = true;
                }
                else if (string.Equals(arg, "--config", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
                {
                    options.ConfigPath = args[++index];
                }
            }

            return options;
        }
    }
}
