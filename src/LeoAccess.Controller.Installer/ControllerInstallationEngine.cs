using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace LeoAccess.Controller.Installer;

public sealed record ControllerInstallOptions(
    string PayloadDirectory,
    string InstallDirectory,
    bool CreateDesktopShortcut = true,
    bool LaunchAfterInstall = true,
    bool Silent = false);

public sealed record ControllerUninstallOptions(
    string InstallDirectory,
    bool PurgeUserData = false,
    bool Silent = false);

public sealed record ControllerInstallProgress(
    string Stage,
    int PercentComplete,
    string PlainEnglishMessage);

public sealed record ControllerInstallResult(
    bool Success,
    bool RolledBack,
    string UserMessage,
    string InstallDirectory,
    string? InstalledExecutablePath,
    string? StartMenuShortcutPath,
    string? DesktopShortcutPath)
{
    public bool LaunchedSuccessfully { get; init; }
}

public interface IControllerSystemExecutor
{
    bool CheckWindowsCompatibility(out string plainEnglishError);
    long GetAvailableDiskSpaceBytes(string targetPath);
    string GetUserDataDirectory();
    string GetStartMenuShortcutPath();
    string GetDesktopShortcutPath();
    void StopRunningControllerProcesses();
    void CreateShortcut(string shortcutPath, string targetExePath, string workingDirectory, string description);
    void DeleteShortcutIfExists(string shortcutPath);
    void WritePerUserUninstallRegistry(string installDir, string uninstallerExePath, string version, long estimatedSizeKb);
    void RemovePerUserUninstallRegistry();
    void RegisterDeepLinkProtocol(string controllerExePath);
    void RemoveDeepLinkProtocol();
    bool LaunchProcess(string exePath, string arguments);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsControllerSystemExecutor : IControllerSystemExecutor
{
    public const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LeoAccess";
    public const string LegacyUninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LeoAccessController";
    public const string DeepLinkProtocolSubKey = @"Software\Classes\leoaccess";

    public bool CheckWindowsCompatibility(out string plainEnglishError)
    {
        if (!OperatingSystem.IsWindows())
        {
            plainEnglishError = "Leo Access Setup requires Microsoft Windows.";
            return false;
        }

        if (!Environment.Is64BitOperatingSystem)
        {
            plainEnglishError = "Leo Access requires 64-bit Windows (x64).";
            return false;
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            plainEnglishError = "Leo Access requires Windows 10 (version 1809 / build 17763) or Windows 11.";
            return false;
        }

        plainEnglishError = string.Empty;
        return true;
    }

    public long GetAvailableDiskSpaceBytes(string targetPath)
    {
        var full = Path.GetFullPath(targetPath);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrWhiteSpace(root))
            return 0;

        var drive = new DriveInfo(root);
        return drive.IsReady ? drive.AvailableFreeSpace : 0;
    }

    public string GetUserDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LeoAccess");

    public string GetStartMenuShortcutPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "Leo Access",
            "Leo Access.lnk");

    public string GetDesktopShortcutPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "Leo Access.lnk");

    public void StopRunningControllerProcesses()
    {
        foreach (var procName in new[] { "LeoAccess.Controller", "LeoAccess.Controller" })
        foreach (var proc in Process.GetProcessesByName(procName))
        {
            try
            {
                if (proc.CloseMainWindow())
                    proc.WaitForExit(3000);
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(4000);
                }
            }
            catch
            {
                // Ignore race if process already exited.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    public void CreateShortcut(string shortcutPath, string targetExePath, string workingDirectory, string description)
    {
        var parent = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);

        var linkType = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"))
            ?? throw new InvalidOperationException("Windows Shell Link COM class is unavailable.");
        var link = (IShellLinkW)(Activator.CreateInstance(linkType)
            ?? throw new InvalidOperationException("Failed to create Windows Shell Link instance."));
        try
        {
            link.SetPath(targetExePath);
            link.SetWorkingDirectory(workingDirectory);
            link.SetDescription(description);
            link.SetIconLocation(targetExePath, 0);

            var file = (IPersistFile)link;
            file.Save(shortcutPath, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
    }

    public void DeleteShortcutIfExists(string shortcutPath)
    {
        if (File.Exists(shortcutPath))
            File.Delete(shortcutPath);
    }

    public void WritePerUserUninstallRegistry(string installDir, string uninstallerExePath, string version, long estimatedSizeKb)
    {
        // Clean up any legacy LeoAccessController Control Panel entry so only "Leo Access" / "DAVINCII" appears.
        Registry.CurrentUser.DeleteSubKeyTree(LegacyUninstallRegistrySubKey, throwOnMissingSubKey: false);

        using var key = Registry.CurrentUser.CreateSubKey(UninstallRegistrySubKey);
        if (key is null)
            return;

        var primaryExe = Path.Combine(installDir, ControllerInstallationEngine.ControllerExecutableName);
        if (!File.Exists(primaryExe))
        {
            var legacyExe = Path.Combine(installDir, ControllerInstallationEngine.LegacyControllerExecutableName);
            if (File.Exists(legacyExe))
                primaryExe = legacyExe;
        }

        key.SetValue("DisplayName", "Leo Access");
        key.SetValue("Publisher", "DAVINCII");
        key.SetValue("DisplayVersion", version);
        key.SetValue("InstallLocation", installDir);
        key.SetValue("DisplayIcon", primaryExe + ",0");
        key.SetValue("UninstallString", $"\"{uninstallerExePath}\" --uninstall --install-dir \"{installDir}\"");
        key.SetValue("QuietUninstallString", $"\"{uninstallerExePath}\" --uninstall --silent --install-dir \"{installDir}\"");
        key.SetValue("EstimatedSize", (int)Math.Clamp(estimatedSizeKb, 1, int.MaxValue), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    public void RemovePerUserUninstallRegistry()
    {
        Registry.CurrentUser.DeleteSubKeyTree(UninstallRegistrySubKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(LegacyUninstallRegistrySubKey, throwOnMissingSubKey: false);
    }

    public void RegisterDeepLinkProtocol(string controllerExePath)
    {
        if (string.IsNullOrWhiteSpace(controllerExePath))
            return;

        using var key = Registry.CurrentUser.CreateSubKey(DeepLinkProtocolSubKey);
        if (key is null)
            return;

        key.SetValue(string.Empty, "URL:LEO ACCESS Protocol");
        key.SetValue("URL Protocol", string.Empty);
        using var command = key.CreateSubKey(@"shell\open\command");
        command?.SetValue(string.Empty, $"\"{controllerExePath}\" \"%1\"");
    }

    public void RemoveDeepLinkProtocol() =>
        Registry.CurrentUser.DeleteSubKeyTree(DeepLinkProtocolSubKey, throwOnMissingSubKey: false);

    public bool LaunchProcess(string exePath, string arguments)
    {
        if (!File.Exists(exePath))
            return false;

        try
        {
            var process = Process.Start(new ProcessStartInfo(exePath, arguments)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
            });
            return process is not null;
        }
        catch
        {
            return false;
        }
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}

public sealed class ControllerInstallationEngine
{
    public const string ControllerExecutableName = "LeoAccess.Controller.exe";
    public const string LegacyControllerExecutableName = "LeoAccess.Controller.exe";
    public const string InstallerExecutableName = "LeoAccess.Controller.Installer.exe";
    public const string LegacyInstallerExecutableName = "LeoAccess.Controller.Installer.exe";
    public const long DiskSpaceSafetyMarginBytes = 150L * 1024L * 1024L;

    private readonly IControllerSystemExecutor _executor;

    public ControllerInstallationEngine(IControllerSystemExecutor? executor = null)
    {
        _executor = executor ?? (OperatingSystem.IsWindows()
            ? new WindowsControllerSystemExecutor()
            : throw new PlatformNotSupportedException("Controller installation is supported on Windows only."));
    }

    public static string GetDefaultInstallDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "LeoAccess",
            "Controller");

    private static string? TryFindControllerExe(string dir)
    {
        var primary = Path.Combine(dir, ControllerExecutableName);
        if (File.Exists(primary)) return primary;
        var legacy = Path.Combine(dir, LegacyControllerExecutableName);
        return File.Exists(legacy) ? legacy : null;
    }

    public static string ResolveDefaultPayloadDirectory()
    {
        var baseDir = AppContext.BaseDirectory;
        var supportingPayload = Path.Combine(baseDir, "Supporting Files", "Payload");
        if (TryFindControllerExe(supportingPayload) is not null)
            return supportingPayload;

        var siblingPayload = Path.Combine(baseDir, "Payload");
        if (TryFindControllerExe(siblingPayload) is not null)
            return siblingPayload;

        if (TryFindControllerExe(baseDir) is not null)
            return baseDir;

        var parentController = Path.GetFullPath(Path.Combine(baseDir, "..", "Controller"));
        if (TryFindControllerExe(parentController) is not null)
            return parentController;

        return siblingPayload;
    }

    public static string GetInstallerVersionString() =>
        typeof(ControllerInstallationEngine).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(ControllerInstallationEngine).Assembly.GetName().Version?.ToString()
        ?? "1.0.0-stage2g";

    public async Task<ControllerInstallResult> InstallOrUpgradeAsync(
        ControllerInstallOptions options,
        IProgress<ControllerInstallProgress>? progress,
        CancellationToken cancellationToken,
        Action<string>? faultInjectionHook = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        progress?.Report(new ControllerInstallProgress("CheckingSystem", 10, "Checking Windows compatibility and disk space..."));

        if (!_executor.CheckWindowsCompatibility(out var compatError))
        {
            return new ControllerInstallResult(false, false, compatError, options.InstallDirectory, null, null, null);
        }

        var payloadDir = Path.GetFullPath(options.PayloadDirectory);
        var installDir = Path.GetFullPath(options.InstallDirectory);
        var payloadExe = TryFindControllerExe(payloadDir);
        if (payloadExe is null)
        {
            return new ControllerInstallResult(
                false,
                false,
                $"The installation files could not be found in '{payloadDir}'. Please extract the entire downloaded ZIP folder first, then run {InstallerExecutableName}.",
                installDir,
                null,
                null,
                null);
        }
        var effectiveExeName = Path.GetFileName(payloadExe);

        var payloadFiles = Directory.GetFiles(payloadDir, "*", SearchOption.AllDirectories);
        var totalPayloadBytes = payloadFiles.Sum(f => new FileInfo(f).Length);
        var requiredBytes = totalPayloadBytes + DiskSpaceSafetyMarginBytes;
        var availableBytes = _executor.GetAvailableDiskSpaceBytes(installDir);
        if (availableBytes < requiredBytes)
        {
            var needMb = (requiredBytes / (1024.0 * 1024.0)).ToString("F0");
            var freeMb = (availableBytes / (1024.0 * 1024.0)).ToString("F0");
            return new ControllerInstallResult(
                false,
                false,
                $"Not enough free disk space to install Leo Access safely (need about {needMb} MB free, found {freeMb} MB).",
                installDir,
                null,
                null,
                null);
        }

        progress?.Report(new ControllerInstallProgress("Preparing", 25, "Closing any open Leo Access window before updating..."));
        await Task.Run(() => _executor.StopRunningControllerProcesses(), cancellationToken);

        var parentDir = Path.GetDirectoryName(installDir) ?? installDir;
        Directory.CreateDirectory(parentDir);

        string? backupDir = null;
        if (Directory.Exists(installDir))
        {
            backupDir = Path.Combine(parentDir, $"{Path.GetFileName(installDir)}.backup-{Guid.NewGuid():N}");
            Directory.Move(installDir, backupDir);
        }

        try
        {
            progress?.Report(new ControllerInstallProgress("CopyingFiles", 55, "Installing Leo Access files..."));
            CopyDirectoryRecursive(payloadDir, installDir, cancellationToken, faultInjectionHook);

            // Copy setup executable AND companion runtime metadata (.dll/.deps.json/.runtimeconfig.json)
            // into installDir so Control Panel uninstall works cleanly offline!
            var selfExe = Environment.ProcessPath;
            var selfName = string.IsNullOrWhiteSpace(selfExe) ? string.Empty : Path.GetFileName(selfExe);
            var isInstallerProcess = selfName.Equals(InstallerExecutableName, StringComparison.OrdinalIgnoreCase)
                || selfName.Equals(LegacyInstallerExecutableName, StringComparison.OrdinalIgnoreCase);
            var installedUninstallerPath = Path.Combine(installDir, isInstallerProcess ? selfName : InstallerExecutableName);
            if (!string.IsNullOrWhiteSpace(selfExe)
                && File.Exists(selfExe)
                && isInstallerProcess
                && !Path.GetFullPath(selfExe).Equals(Path.GetFullPath(installedUninstallerPath), StringComparison.OrdinalIgnoreCase))
            {
                var selfDir = Path.GetDirectoryName(selfExe)!;
                var selfBase = Path.GetFileNameWithoutExtension(selfExe);
                File.Copy(selfExe, installedUninstallerPath, overwrite: true);
                foreach (var ext in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
                {
                    var companionSrc = Path.Combine(selfDir, selfBase + ext);
                    if (File.Exists(companionSrc))
                        File.Copy(companionSrc, Path.Combine(installDir, selfBase + ext), overwrite: true);
                }
            }
            else if (!File.Exists(installedUninstallerPath))
            {
                installedUninstallerPath = Path.Combine(AppContext.BaseDirectory, InstallerExecutableName);
            }

            var targetExePath = Path.Combine(installDir, effectiveExeName);

            progress?.Report(new ControllerInstallProgress("Shortcuts", 80, "Creating Start Menu shortcut and registering Leo Access..."));
            var startMenuPath = _executor.GetStartMenuShortcutPath();
            _executor.CreateShortcut(startMenuPath, targetExePath, installDir, "Leo Access — Secure Remote Access by DAVINCII");

            string? desktopPath = null;
            if (options.CreateDesktopShortcut)
            {
                desktopPath = _executor.GetDesktopShortcutPath();
                _executor.CreateShortcut(desktopPath, targetExePath, installDir, "Leo Access");
            }

            // Clean up any legacy LeoAccess shortcuts left by earlier Stage2G versions.
            var legacyDesktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "LeoAccess.lnk");
            var legacyStart = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "LeoAccess", "LeoAccess.lnk");
            if (!string.Equals(legacyDesktop, desktopPath, StringComparison.OrdinalIgnoreCase))
                _executor.DeleteShortcutIfExists(legacyDesktop);
            if (!string.Equals(legacyStart, startMenuPath, StringComparison.OrdinalIgnoreCase))
                _executor.DeleteShortcutIfExists(legacyStart);

            var estimatedKb = Math.Max(1024L, totalPayloadBytes / 1024L);
            _executor.WritePerUserUninstallRegistry(installDir, installedUninstallerPath, GetInstallerVersionString(), estimatedKb);
            _executor.RegisterDeepLinkProtocol(targetExePath);

            if (backupDir is not null && Directory.Exists(backupDir))
            {
                try { Directory.Delete(backupDir, recursive: true); } catch { }
            }

            progress?.Report(new ControllerInstallProgress("Complete", 100, "Leo Access is installed and ready!"));

            var launched = false;
            // Refresh Explorer's icon cache so the new L icon replaces any cached
            // old emblem/lion image in the taskbar, Start Menu and Control Panel.
            try
            {
                var ie4uinit = Path.Combine(Environment.SystemDirectory, "ie4uinit.exe");
                if (File.Exists(ie4uinit))
                    _executor.LaunchProcess(ie4uinit, "-show");
            }
            catch
            {
            }

            if (options.LaunchAfterInstall)
                launched = _executor.LaunchProcess(targetExePath, string.Empty);

            return new ControllerInstallResult(
                true,
                false,
                launched
                    ? "Leo Access has been installed and is starting."
                    : "Leo Access has been installed cleanly. Use the shortcut to start it.",
                installDir,
                targetExePath,
                startMenuPath,
                desktopPath)
            {
                LaunchedSuccessfully = launched
            };
        }
        catch (Exception ex)
        {
            var rolledBack = false;
            try
            {
                if (Directory.Exists(installDir))
                    Directory.Delete(installDir, recursive: true);
                if (backupDir is not null && Directory.Exists(backupDir))
                {
                    Directory.Move(backupDir, installDir);
                    rolledBack = true;
                }
            }
            catch
            {
                // Preserve failure reporting.
            }

            return new ControllerInstallResult(
                false,
                rolledBack,
                rolledBack
                    ? $"Installation did not complete ({ex.Message}), so your previous version was restored safely."
                    : $"Installation could not finish ({ex.Message}).",
                installDir,
                null,
                null,
                null);
        }
    }

    public async Task<ControllerInstallResult> UninstallAsync(
        ControllerUninstallOptions options,
        IProgress<ControllerInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        progress?.Report(new ControllerInstallProgress("ClosingApp", 20, "Closing LeoAccess if it is running..."));
        await Task.Run(() => _executor.StopRunningControllerProcesses(), cancellationToken);

        progress?.Report(new ControllerInstallProgress("RemovingShortcuts", 50, "Removing shortcuts and Windows Apps registration..."));
        _executor.DeleteShortcutIfExists(_executor.GetStartMenuShortcutPath());
        _executor.DeleteShortcutIfExists(_executor.GetDesktopShortcutPath());
        _executor.RemovePerUserUninstallRegistry();
        _executor.RemoveDeepLinkProtocol();

        progress?.Report(new ControllerInstallProgress("RemovingFiles", 80, "Removing application program files..."));
        var installDir = Path.GetFullPath(options.InstallDirectory);
        var selfExe = Environment.ProcessPath;
        if (Directory.Exists(installDir))
        {
            foreach (var file in Directory.GetFiles(installDir, "*", SearchOption.AllDirectories))
            {
                if (!string.IsNullOrWhiteSpace(selfExe)
                    && Path.GetFullPath(file).Equals(Path.GetFullPath(selfExe), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try { File.Delete(file); } catch { }
            }

            foreach (var dir in Directory.GetDirectories(installDir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir, recursive: false);
                }
                catch
                {
                    // Ignore locked directory while uninstaller exits.
                }
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(installDir).Any())
                    Directory.Delete(installDir, recursive: false);
            }
            catch
            {
                // Best-effort cleanup if selfExe sits inside installDir.
            }
        }

        if (options.PurgeUserData)
        {
            var userDataDir = _executor.GetUserDataDirectory();
            if (Directory.Exists(userDataDir))
            {
                // %LOCALAPPDATA%\LeoAccess is shared with the per-user Host Agent
                // (agent-config.json, HostSecrets, logs). Delete only Controller-owned data.
                try
                {
                    foreach (var file in Directory.EnumerateFiles(userDataDir, "controller-config*", SearchOption.TopDirectoryOnly))
                    {
                        try { File.Delete(file); } catch { }
                    }
                    foreach (var child in new[] { "Gallery", "WebView2" })
                    {
                        var path = Path.Combine(userDataDir, child);
                        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
                    }
                }
                catch
                {
                    // Best-effort purge.
                }
            }
        }

        progress?.Report(new ControllerInstallProgress("Complete", 100, "LeoAccess has been uninstalled."));
        return new ControllerInstallResult(
            true,
            false,
            options.PurgeUserData
                ? "LeoAccess and its saved user settings have been removed."
                : "LeoAccess has been uninstalled cleanly. Your saved configuration and device identity were preserved.",
            installDir,
            null,
            null,
            null);
    }

    private static void CopyDirectoryRecursive(
        string sourceDir,
        string targetDir,
        CancellationToken cancellationToken,
        Action<string>? faultInjectionHook)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var dir in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(sourceDir, dir);
            Directory.CreateDirectory(Path.Combine(targetDir, rel));
        }

        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(sourceDir, file);
            faultInjectionHook?.Invoke(rel);
            var dst = Path.Combine(targetDir, rel);
            var parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);
            File.Copy(file, dst, overwrite: true);
        }
    }
}
