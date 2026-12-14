using System.Diagnostics;

namespace LocalDrop.Linux.Services;

/// <summary>
/// Manages Linux Mint desktop integration:
/// 1) XDG desktop entry (~/.local/share/applications/localdrop.desktop)
/// 2) Nemo file manager right-click action (~/.local/share/nemo/actions/localdrop-send.nemo_action)
/// </summary>
public sealed class LinuxDesktopIntegrationService
{
    private static string HomeDir => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string DesktopFilePath =>
        Path.Combine(HomeDir, ".local", "share", "applications", "localdrop.desktop");

    private static string NemoActionPath =>
        Path.Combine(HomeDir, ".local", "share", "nemo", "actions", "localdrop-send.nemo_action");

    public bool IsRegistered()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        return File.Exists(DesktopFilePath) || File.Exists(NemoActionPath);
    }

    public (bool Success, string Message) SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsLinux())
        {
            return (false, "Integracja z pulpitem Linux Mint jest dostępna tylko na systemie Linux.");
        }

        try
        {
            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return (false, "Nie udało się ustalić ścieżki pliku wykonywalnego Local Drop.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(DesktopFilePath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(NemoActionPath)!);

                string desktopContent = $"""
                    [Desktop Entry]
                    Type=Application
                    Name=Local Drop
                    Comment=Szybkie wielowątkowe przesyłanie plików w sieci lokalnej
                    Exec="{exePath}" %F
                    Terminal=false
                    Categories=Network;FileTransfer;Utility;
                    StartupNotify=true
                    """;
                File.WriteAllText(DesktopFilePath, desktopContent.Replace("\r\n", "\n"));

                string nemoActionContent = $"""
                    [Nemo Action]
                    Name=Wyślij przez Local Drop
                    Comment=Wyślij zaznaczone pliki lub foldery przez Local Drop
                    Exec="{exePath}" %F
                    Selection=any
                    Extensions=any;
                    Quote=double
                    """;
                File.WriteAllText(NemoActionPath, nemoActionContent.Replace("\r\n", "\n"));

                return (true, "Dodano skrót do menu aplikacji oraz menu prawego przycisku w Nemo (Linux Mint).");
            }
            else
            {
                if (File.Exists(DesktopFilePath))
                {
                    File.Delete(DesktopFilePath);
                }

                if (File.Exists(NemoActionPath))
                {
                    File.Delete(NemoActionPath);
                }

                return (true, "Usunięto integrację z menu aplikacji i Nemo.");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Nie udało się zaktualizować integracji pulpitu: {ex.Message}");
        }
    }

    public static void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            string fileName = OperatingSystem.IsLinux() ? "xdg-open" : path;
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = !OperatingSystem.IsLinux()
            };
            if (OperatingSystem.IsLinux())
            {
                psi.ArgumentList.Add(path);
            }

            Process.Start(psi);
        }
        catch
        {
            // Ignore shell open failure.
        }
    }
}
