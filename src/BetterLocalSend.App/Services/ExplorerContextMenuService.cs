using System.Diagnostics;
using Microsoft.Win32;

namespace BetterLocalSend.App.Services;

/// <summary>
/// Registers or removes the Windows Explorer context menu entries under <c>HKCU\Software\Classes</c>
/// (no administrator privileges required).
/// </summary>
public sealed class ExplorerContextMenuService
{
    private const string FileShellKeyPath = @"Software\Classes\*\shell\LocalDrop";
    private const string DirectoryShellKeyPath = @"Software\Classes\Directory\shell\LocalDrop";
    private const string MenuLabel = "Wyślij przez Local Drop";

    public bool IsRegistered()
    {
        try
        {
            using RegistryKey? fileKey = Registry.CurrentUser.OpenSubKey($@"{FileShellKeyPath}\command");
            using RegistryKey? dirKey = Registry.CurrentUser.OpenSubKey($@"{DirectoryShellKeyPath}\command");
            return fileKey?.GetValue(null) is string fileCmd && !string.IsNullOrWhiteSpace(fileCmd) &&
                   dirKey?.GetValue(null) is string dirCmd && !string.IsNullOrWhiteSpace(dirCmd);
        }
        catch
        {
            return false;
        }
    }

    public (bool Success, string? ErrorMessage) SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    exePath = Process.GetCurrentProcess().MainModule?.FileName;
                }

                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return (false, "Nie udało się ustalić ścieżki pliku wykonywalnego Local Drop.");
                }

                string commandValue = $"\"{exePath}\" --send \"%1\"";
                RegisterShellEntry(FileShellKeyPath, exePath, commandValue);
                RegisterShellEntry(DirectoryShellKeyPath, exePath, commandValue);
            }
            else
            {
                DeleteSubKeyTreeSafe(FileShellKeyPath);
                DeleteSubKeyTreeSafe(DirectoryShellKeyPath);
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"Nie udało się zaktualizować menu kontekstowego Eksploratora: {ex.Message}");
        }
    }

    private static void RegisterShellEntry(string keyPath, string exePath, string commandValue)
    {
        using RegistryKey shellKey = Registry.CurrentUser.CreateSubKey(keyPath, writable: true)
            ?? throw new InvalidOperationException($"Cannot open registry key HKCU\\{keyPath}");
        shellKey.SetValue(null, MenuLabel, RegistryValueKind.String);
        shellKey.SetValue("Icon", $"\"{exePath}\",0", RegistryValueKind.String);

        using RegistryKey commandKey = shellKey.CreateSubKey("command", writable: true)
            ?? throw new InvalidOperationException($"Cannot open registry key HKCU\\{keyPath}\\command");
        commandKey.SetValue(null, commandValue, RegistryValueKind.String);
    }

    private static void DeleteSubKeyTreeSafe(string keyPath)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
        }
        catch (ArgumentException)
        {
            // Key does not exist.
        }
    }
}
