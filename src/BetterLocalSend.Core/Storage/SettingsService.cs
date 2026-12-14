using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterLocalSend.Core.Security;

namespace BetterLocalSend.Core.Storage;

public sealed class TrustedDeviceEntry
{
    public string DeviceId { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public DateTimeOffset TrustedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AppSettings
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string Alias { get; set; } = Environment.MachineName;
    public string DownloadDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "BetterLocalSend");
    public int Port { get; set; } = 53318;
    public int DefaultThreadCount { get; set; } = 8;
    public int DefaultChunkSizeMb { get; set; } = 4;
    public bool RequirePin { get; set; }
    public string? PinHash { get; set; }
    public List<string> TrustedDeviceIds { get; set; } = new();
    public List<TrustedDeviceEntry> TrustedDevices { get; set; } = new();
    public string Theme { get; set; } = "Dark";
    public bool RegisterContextMenu { get; set; }
    public bool MinimizeToTray { get; set; } = true;
}

/// <summary>
/// Persists application settings, PBKDF2-SHA256 PIN hashes, and trusted device lists in <c>settings.json</c>.
/// </summary>
public sealed class SettingsService
{
    private const int SaltSize = 16;
    private const int Pbkdf2Iterations = 100_000;
    private const int Pbkdf2HashSize = 32;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly Lock _gate = new();
    private AppSettings _current;

    public SettingsService(string? appDataBaseDir = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(appDataBaseDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BetterLocalSend")
            : appDataBaseDir;

        Directory.CreateDirectory(baseDir);
        SettingsFilePath = Path.Combine(baseDir, "settings.json");
        _current = new AppSettings();
        Load();
    }

    public AppSettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public string SettingsFilePath { get; }

    public event Action<AppSettings>? SettingsChanged;

    public AppSettings Load()
    {
        AppSettings loaded;
        bool shouldWriteInitial = false;

        lock (_gate)
        {
            if (File.Exists(SettingsFilePath))
            {
                try
                {
                    string json = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
                    loaded = string.IsNullOrWhiteSpace(json)
                        ? new AppSettings()
                        : JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                }
                catch (JsonException)
                {
                    loaded = new AppSettings();
                    shouldWriteInitial = true;
                }
            }
            else
            {
                loaded = new AppSettings();
                shouldWriteInitial = true;
            }

            Normalize(loaded);
            _current = loaded;

            if (shouldWriteInitial)
            {
                WriteSettingsFile(loaded);
            }
        }

        return loaded;
    }

    public async Task<AppSettings> LoadAsync()
    {
        string? json = null;
        if (File.Exists(SettingsFilePath))
        {
            json = await File.ReadAllTextAsync(SettingsFilePath, Encoding.UTF8).ConfigureAwait(false);
        }

        AppSettings loaded;
        bool shouldWriteInitial = json is null;

        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                loaded = new AppSettings();
            }
            else
            {
                try
                {
                    loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                }
                catch (JsonException)
                {
                    loaded = new AppSettings();
                    shouldWriteInitial = true;
                }
            }

            Normalize(loaded);
            _current = loaded;
        }

        if (shouldWriteInitial)
        {
            await SaveAsync().ConfigureAwait(false);
        }

        return loaded;
    }

    public void Save()
    {
        AppSettings snapshot;
        lock (_gate)
        {
            Normalize(_current);
            WriteSettingsFile(_current);
            snapshot = _current;
        }

        SettingsChanged?.Invoke(snapshot);
    }

    public async Task SaveAsync()
    {
        string json;
        AppSettings snapshot;
        lock (_gate)
        {
            Normalize(_current);
            json = JsonSerializer.Serialize(_current, JsonOptions);
            snapshot = _current;
        }

        await WriteSettingsJsonAsync(json).ConfigureAwait(false);
        SettingsChanged?.Invoke(snapshot);
    }

    public void SetPin(string? pin)
    {
        AppSettings snapshot;
        lock (_gate)
        {
            if (string.IsNullOrEmpty(pin))
            {
                _current.PinHash = null;
            }
            else
            {
                byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
                byte[] hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, Pbkdf2HashSize);
                _current.PinHash = $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
            }

            Normalize(_current);
            WriteSettingsFile(_current);
            snapshot = _current;
        }

        SettingsChanged?.Invoke(snapshot);
    }

    public bool VerifyPin(string? pin)
    {
        bool requirePin;
        string? storedHash;
        lock (_gate)
        {
            requirePin = _current.RequirePin;
            storedHash = _current.PinHash;
        }

        if (!requirePin)
        {
            return true;
        }

        if (string.IsNullOrEmpty(storedHash) || string.IsNullOrEmpty(pin))
        {
            return false;
        }

        string[] parts = storedHash.Split(':', StringSplitOptions.None);
        if (parts.Length != 2)
        {
            return false;
        }

        try
        {
            byte[] salt = Convert.FromBase64String(parts[0]);
            byte[] expectedHash = Convert.FromBase64String(parts[1]);
            if (salt.Length == 0 || expectedHash.Length == 0)
            {
                return false;
            }

            byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, expectedHash.Length);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public bool IsDeviceTrusted(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        lock (_gate)
        {
            return _current.TrustedDeviceIds.Contains(deviceId, StringComparer.Ordinal) ||
                   _current.TrustedDevices.Any(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        }
    }

    public void TrustDevice(string deviceId, string alias = "", string fingerprint = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        AppSettings snapshot;
        lock (_gate)
        {
            if (!_current.TrustedDeviceIds.Contains(deviceId, StringComparer.Ordinal))
            {
                _current.TrustedDeviceIds.Add(deviceId);
            }

            string normalizedFp = CertificateService.NormalizeFingerprint(fingerprint);
            TrustedDeviceEntry? existing = _current.TrustedDevices
                .FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));

            if (existing is null)
            {
                _current.TrustedDevices.Add(new TrustedDeviceEntry
                {
                    DeviceId = deviceId,
                    Alias = alias ?? string.Empty,
                    Fingerprint = normalizedFp,
                    TrustedAt = DateTimeOffset.UtcNow
                });
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(alias))
                {
                    existing.Alias = alias;
                }

                if (!string.IsNullOrWhiteSpace(normalizedFp))
                {
                    existing.Fingerprint = normalizedFp;
                }

                existing.TrustedAt = DateTimeOffset.UtcNow;
            }

            Normalize(_current);
            WriteSettingsFile(_current);
            snapshot = _current;
        }

        SettingsChanged?.Invoke(snapshot);
    }

    public void UntrustDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        AppSettings snapshot;
        lock (_gate)
        {
            _current.TrustedDeviceIds.RemoveAll(id => string.Equals(id, deviceId, StringComparison.Ordinal));
            _current.TrustedDevices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));

            Normalize(_current);
            WriteSettingsFile(_current);
            snapshot = _current;
        }

        SettingsChanged?.Invoke(snapshot);
    }

    private static void Normalize(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.DeviceId))
        {
            settings.DeviceId = Guid.NewGuid().ToString("N");
        }

        if (string.IsNullOrWhiteSpace(settings.Alias))
        {
            settings.Alias = Environment.MachineName;
        }

        if (string.IsNullOrWhiteSpace(settings.DownloadDirectory))
        {
            settings.DownloadDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "BetterLocalSend");
        }

        if (settings.Port is < 1 or > 65535)
        {
            settings.Port = 53318;
        }

        settings.DefaultThreadCount = Math.Clamp(settings.DefaultThreadCount, 1, 16);
        settings.DefaultChunkSizeMb = Math.Clamp(settings.DefaultChunkSizeMb, 1, 16);

        if (string.IsNullOrWhiteSpace(settings.Theme))
        {
            settings.Theme = "Dark";
        }

        settings.TrustedDeviceIds ??= [];
        settings.TrustedDevices ??= [];

        var distinctIds = new HashSet<string>(StringComparer.Ordinal);
        var normalizedIds = new List<string>();
        foreach (string id in settings.TrustedDeviceIds)
        {
            if (!string.IsNullOrWhiteSpace(id) && distinctIds.Add(id))
            {
                normalizedIds.Add(id);
            }
        }

        var normalizedDevices = new List<TrustedDeviceEntry>();
        var deviceMap = new Dictionary<string, TrustedDeviceEntry>(StringComparer.Ordinal);
        foreach (TrustedDeviceEntry entry in settings.TrustedDevices)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.DeviceId))
            {
                continue;
            }

            if (!deviceMap.ContainsKey(entry.DeviceId))
            {
                entry.Fingerprint = CertificateService.NormalizeFingerprint(entry.Fingerprint);
                deviceMap[entry.DeviceId] = entry;
                normalizedDevices.Add(entry);
            }

            if (distinctIds.Add(entry.DeviceId))
            {
                normalizedIds.Add(entry.DeviceId);
            }
        }

        foreach (string id in normalizedIds)
        {
            if (!deviceMap.ContainsKey(id))
            {
                var created = new TrustedDeviceEntry
                {
                    DeviceId = id,
                    Alias = id,
                    TrustedAt = DateTimeOffset.UtcNow
                };
                deviceMap[id] = created;
                normalizedDevices.Add(created);
            }
        }

        settings.TrustedDeviceIds = normalizedIds;
        settings.TrustedDevices = normalizedDevices;
    }

    private void WriteSettingsFile(AppSettings settings)
    {
        string? dir = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(settings, JsonOptions);
        string tempPath = $"{SettingsFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Ignore temp cleanup failure.
                }
            }
        }
    }

    private async Task WriteSettingsJsonAsync(string json)
    {
        string? dir = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{SettingsFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8).ConfigureAwait(false);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Ignore temp cleanup failure.
                }
            }
        }
    }
}
