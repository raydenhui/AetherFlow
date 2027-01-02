using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AetherFlow.Core.Web;

/// <summary>
/// Session metadata returned on successful pairing or device-token authentication.
/// <see cref="Token"/> is populated only on initial pairing redemption and never stored in plaintext.
/// </summary>
public sealed record PairedDeviceSession(
    string DeviceId,
    string Label,
    string RemoteIp,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset LastSeenUtc,
    bool Persistent,
    string? Token = null);

/// <summary>
/// Thread-safe pairing code, salted SHA-256 device-token store, and per-IP rate limiter
/// for the opt-in LAN phone remote.
/// </summary>
public sealed class RemotePairingManager
{
    public static readonly TimeSpan PairingTtl = TimeSpan.FromSeconds(120);
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(60);
    public const int MaxTrackedIps = 64;
    public const int MaxPairedDevices = 8;

    private const int PairingCodeBytes = 16;
    private const int DeviceTokenBytes = 32;
    private const int TokenSaltBytes = 16;
    private const int TokenHashBytes = 32;
    private const int MaxLabelLength = 32;
    private const string DefaultDeviceLabel = "Phone";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly object _gate = new();
    private readonly string? _storagePath;
    private readonly TimeProvider _time;
    private readonly List<DeviceRecord> _devices = [];
    private readonly Dictionary<string, IpAttemptState> _ipAttempts = new(StringComparer.OrdinalIgnoreCase);

    private bool _persistEnabled;
    private ActivePairing? _activePairing;

    public RemotePairingManager(
        string? storagePath = null,
        bool persistEnabled = true,
        TimeProvider? time = null)
    {
        _storagePath = string.IsNullOrWhiteSpace(storagePath) ? null : storagePath.Trim();
        _persistEnabled = persistEnabled;
        _time = time ?? TimeProvider.System;

        if (_storagePath is not null && _persistEnabled)
            LoadPersistedDevicesLocked();
    }

    public bool PersistenceEnabled
    {
        get
        {
            lock (_gate)
                return _persistEnabled;
        }
    }

    /// <summary>
    /// Toggles disk persistence for paired devices. Turning persistence off keeps current sessions
    /// in memory and deletes any persisted file so device hashes do not remain on disk.
    /// </summary>
    public void SetPersistenceEnabled(bool enabled)
    {
        lock (_gate)
        {
            _persistEnabled = enabled;
            foreach (var device in _devices)
                device.Persistent = enabled;

            if (enabled)
                PersistDevicesLocked();
            else
                DeletePersistedFileLocked();
        }
    }

    /// <summary>
    /// Generates a fresh 128-bit single-use pairing code and QR matrix, replacing any previous unconsumed code.
    /// </summary>
    public (RemotePairingCodeResponse Info, QrMatrix Matrix) CreatePairingCode(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);

        var code = GenerateBase64UrlToken(PairingCodeBytes);
        var url = $"{baseUrl.TrimEnd('/')}/remote?pair={code}";
        var matrix = QrCodeEncoder.Encode(url);
        var svg = matrix.ToSvg();

        DateTimeOffset expiresAt;
        lock (_gate)
        {
            expiresAt = _time.GetUtcNow() + PairingTtl;
            _activePairing = new ActivePairing(
                Encoding.UTF8.GetBytes(code),
                url,
                expiresAt);
        }

        var response = new RemotePairingCodeResponse(
            code,
            url,
            expiresAt,
            (int)PairingTtl.TotalSeconds,
            svg,
            matrix.Size);

        return (response, matrix);
    }

    public ActivePairingCodeInfo? GetActivePairingInfo()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (_activePairing is null)
                return null;

            if (now >= _activePairing.ExpiresAtUtc)
            {
                _activePairing = null;
                return null;
            }

            var remaining = (int)Math.Ceiling((_activePairing.ExpiresAtUtc - now).TotalSeconds);
            return new ActivePairingCodeInfo(
                _activePairing.Url,
                _activePairing.ExpiresAtUtc,
                Math.Max(1, remaining));
        }
    }

    /// <summary>
    /// Atomically redeems the active single-use pairing code and issues a 256-bit device token.
    /// </summary>
    public bool TryRedeemPairingCode(
        string code,
        string remoteIp,
        string? rawLabel,
        out PairedDeviceSession? session,
        out bool rateLimited,
        out string? error)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var ip = NormalizeIp(remoteIp);

            if (IsLockedOutLocked(ip, now))
            {
                session = null;
                rateLimited = true;
                error = "Too many failed attempts. Try again later.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(code) || _activePairing is null)
            {
                RecordFailureLocked(ip, now);
                session = null;
                rateLimited = false;
                error = "Pairing code is missing or expired.";
                return false;
            }

            if (now >= _activePairing.ExpiresAtUtc)
            {
                _activePairing = null;
                RecordFailureLocked(ip, now);
                session = null;
                rateLimited = false;
                error = "Pairing code is missing or expired.";
                return false;
            }

            var suppliedBytes = Encoding.UTF8.GetBytes(code);
            if (!CryptographicOperations.FixedTimeEquals(_activePairing.CodeBytes, suppliedBytes))
            {
                RecordFailureLocked(ip, now);
                session = null;
                rateLimited = false;
                error = "Invalid pairing code.";
                return false;
            }

            if (_devices.Count >= MaxPairedDevices)
            {
                session = null;
                rateLimited = false;
                error = $"Maximum of {MaxPairedDevices} paired devices reached. Revoke an existing device first.";
                return false;
            }

            _activePairing = null;
            _ipAttempts.Remove(ip);

            var rawToken = GenerateBase64UrlToken(DeviceTokenBytes);
            var salt = RandomNumberGenerator.GetBytes(TokenSaltBytes);
            var hash = ComputeTokenHash(salt, rawToken);
            var device = new DeviceRecord
            {
                DeviceId = Guid.NewGuid().ToString("N"),
                Label = SanitizeLabel(rawLabel),
                RemoteIp = ip,
                Salt = salt,
                TokenHash = hash,
                PairedAtUtc = now,
                LastSeenUtc = now,
                IsConnected = false,
                Persistent = _persistEnabled
            };

            _devices.Add(device);
            if (_persistEnabled)
                PersistDevicesLocked();

            session = new PairedDeviceSession(
                device.DeviceId,
                device.Label,
                device.RemoteIp,
                device.PairedAtUtc,
                device.LastSeenUtc,
                device.Persistent,
                rawToken);
            rateLimited = false;
            error = null;
            return true;
        }
    }

    /// <summary>
    /// Verifies a paired device token against stored salted SHA-256 hashes in constant time.
    /// </summary>
    public bool TryAuthenticateDeviceToken(
        string token,
        string remoteIp,
        out PairedDeviceSession? session,
        out bool rateLimited)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var ip = NormalizeIp(remoteIp);

            if (IsLockedOutLocked(ip, now))
            {
                session = null;
                rateLimited = true;
                return false;
            }

            if (string.IsNullOrEmpty(token))
            {
                RecordFailureLocked(ip, now);
                session = null;
                rateLimited = false;
                return false;
            }

            DeviceRecord? matched = null;
            foreach (var device in _devices)
            {
                var candidateHash = ComputeTokenHash(device.Salt, token);
                if (CryptographicOperations.FixedTimeEquals(device.TokenHash, candidateHash))
                    matched = device;
            }

            if (matched is null)
            {
                RecordFailureLocked(ip, now);
                session = null;
                rateLimited = false;
                return false;
            }

            _ipAttempts.Remove(ip);
            matched.LastSeenUtc = now;
            matched.RemoteIp = ip;
            if (_persistEnabled)
                PersistDevicesLocked();

            session = new PairedDeviceSession(
                matched.DeviceId,
                matched.Label,
                matched.RemoteIp,
                matched.PairedAtUtc,
                matched.LastSeenUtc,
                matched.Persistent);
            rateLimited = false;
            return true;
        }
    }

    public bool MarkConnected(string deviceId, bool connected)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        lock (_gate)
        {
            var device = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (device is null)
                return false;

            device.IsConnected = connected;
            device.LastSeenUtc = _time.GetUtcNow();
            return true;
        }
    }

    public bool RenameDevice(string deviceId, string newLabel)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        lock (_gate)
        {
            var device = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (device is null)
                return false;

            device.Label = SanitizeLabel(newLabel);
            if (_persistEnabled)
                PersistDevicesLocked();
            return true;
        }
    }

    public bool RevokeDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        lock (_gate)
        {
            var removed = _devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (removed == 0)
                return false;

            if (_persistEnabled)
                PersistDevicesLocked();
            return true;
        }
    }

    public int RevokeAll()
    {
        lock (_gate)
        {
            var count = _devices.Count;
            _devices.Clear();
            // Clear any unconsumed pairing code too so a panic revoke stops pending handshakes.
            _activePairing = null;
            if (_persistEnabled)
                PersistDevicesLocked();
            return count;
        }
    }

    public IReadOnlyList<RemoteDeviceSnapshot> GetDeviceSnapshots()
    {
        lock (_gate)
        {
            return _devices
                .OrderByDescending(d => d.PairedAtUtc)
                .Select(d => new RemoteDeviceSnapshot(
                    d.DeviceId,
                    d.Label,
                    d.RemoteIp,
                    d.PairedAtUtc,
                    d.LastSeenUtc,
                    d.IsConnected,
                    d.Persistent))
                .ToList();
        }
    }

    private static string GenerateBase64UrlToken(int byteLength)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static byte[] ComputeTokenHash(byte[] salt, string token)
    {
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var buffer = new byte[salt.Length + tokenBytes.Length];
        Buffer.BlockCopy(salt, 0, buffer, 0, salt.Length);
        Buffer.BlockCopy(tokenBytes, 0, buffer, salt.Length, tokenBytes.Length);
        return SHA256.HashData(buffer);
    }

    private static string NormalizeIp(string? remoteIp)
        => string.IsNullOrWhiteSpace(remoteIp) ? "unknown" : remoteIp.Trim();

    private static string SanitizeLabel(string? rawLabel)
    {
        if (string.IsNullOrWhiteSpace(rawLabel))
            return DefaultDeviceLabel;

        var builder = new StringBuilder(Math.Min(rawLabel.Length, MaxLabelLength));
        var lastWasSpace = true;

        foreach (var ch in rawLabel)
        {
            if (char.IsControl(ch))
                continue;

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && builder.Length < MaxLabelLength)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            if (char.IsHighSurrogate(ch))
            {
                if (builder.Length + 2 > MaxLabelLength)
                    break;
            }
            else if (builder.Length >= MaxLabelLength)
            {
                break;
            }

            builder.Append(ch);
            lastWasSpace = false;
        }

        var cleaned = builder.ToString().Trim();
        return cleaned.Length == 0 ? DefaultDeviceLabel : cleaned;
    }

    private bool IsLockedOutLocked(string ip, DateTimeOffset now)
    {
        PruneExpiredAttemptsLocked(now);
        if (!_ipAttempts.TryGetValue(ip, out var state))
            return false;

        if (state.LockedUntilUtc is DateTimeOffset lockedUntil && now < lockedUntil)
            return true;

        if (state.LockedUntilUtc is not null)
            _ipAttempts.Remove(ip);

        return false;
    }

    private void RecordFailureLocked(string ip, DateTimeOffset now)
    {
        PruneExpiredAttemptsLocked(now);
        if (!_ipAttempts.TryGetValue(ip, out var state))
        {
            if (_ipAttempts.Count >= MaxTrackedIps)
                EvictOldestAttemptLocked();

            state = new IpAttemptState();
            _ipAttempts[ip] = state;
        }

        state.FailedAttempts++;
        state.LastAttemptUtc = now;
        if (state.FailedAttempts >= MaxFailedAttempts)
            state.LockedUntilUtc = now + LockoutDuration;
    }

    private void PruneExpiredAttemptsLocked(DateTimeOffset now)
    {
        if (_ipAttempts.Count == 0)
            return;

        List<string>? expired = null;
        foreach (var (key, state) in _ipAttempts)
        {
            var lockoutExpired = state.LockedUntilUtc is DateTimeOffset lockedUntil && now >= lockedUntil;
            var idleExpired = state.LockedUntilUtc is null && now - state.LastAttemptUtc >= LockoutDuration;
            if (lockoutExpired || idleExpired)
            {
                expired ??= [];
                expired.Add(key);
            }
        }

        if (expired is null)
            return;

        foreach (var key in expired)
            _ipAttempts.Remove(key);
    }

    private void EvictOldestAttemptLocked()
    {
        string? candidateKey = null;
        DateTimeOffset oldest = DateTimeOffset.MaxValue;

        foreach (var (key, state) in _ipAttempts)
        {
            if (state.LastAttemptUtc < oldest)
            {
                oldest = state.LastAttemptUtc;
                candidateKey = key;
            }
        }

        if (candidateKey is not null)
            _ipAttempts.Remove(candidateKey);
    }

    private void LoadPersistedDevicesLocked()
    {
        if (_storagePath is null || !File.Exists(_storagePath))
            return;

        try
        {
            var json = File.ReadAllText(_storagePath, Encoding.UTF8);
            var persisted = JsonSerializer.Deserialize<List<PersistedDeviceRecord>>(json, JsonOptions);
            if (persisted is null)
                return;

            foreach (var entry in persisted)
            {
                if (_devices.Count >= MaxPairedDevices)
                    break;

                if (string.IsNullOrWhiteSpace(entry.DeviceId) ||
                    string.IsNullOrWhiteSpace(entry.SaltBase64) ||
                    string.IsNullOrWhiteSpace(entry.TokenHashBase64))
                {
                    continue;
                }

                byte[] salt;
                byte[] hash;
                try
                {
                    salt = Convert.FromBase64String(entry.SaltBase64);
                    hash = Convert.FromBase64String(entry.TokenHashBase64);
                }
                catch (FormatException)
                {
                    continue;
                }

                if (salt.Length != TokenSaltBytes || hash.Length != TokenHashBytes)
                    continue;

                _devices.Add(new DeviceRecord
                {
                    DeviceId = entry.DeviceId.Trim(),
                    Label = SanitizeLabel(entry.Label),
                    RemoteIp = NormalizeIp(entry.RemoteIp),
                    Salt = salt,
                    TokenHash = hash,
                    PairedAtUtc = entry.PairedAtUtc,
                    LastSeenUtc = entry.LastSeenUtc,
                    IsConnected = false,
                    Persistent = true
                });
            }
        }
        catch
        {
            // Fail open on corrupt or unreadable pairing storage.
        }
    }

    private void PersistDevicesLocked()
    {
        if (_storagePath is null)
            return;

        string? tempPath = null;
        try
        {
            var dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var payload = _devices.Select(d => new PersistedDeviceRecord(
                d.DeviceId,
                d.Label,
                d.RemoteIp,
                Convert.ToBase64String(d.Salt),
                Convert.ToBase64String(d.TokenHash),
                d.PairedAtUtc,
                d.LastSeenUtc)).ToList();

            var json = JsonSerializer.Serialize(payload, JsonOptions);
            tempPath = $"{_storagePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, _storagePath, overwrite: true);
        }
        catch
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); }
                catch { /* Best effort cleanup. */ }
            }
        }
    }

    private void DeletePersistedFileLocked()
    {
        if (_storagePath is null || !File.Exists(_storagePath))
            return;

        try
        {
            File.Delete(_storagePath);
        }
        catch
        {
            // Best effort removal when persistence is disabled.
        }
    }

    private sealed record ActivePairing(byte[] CodeBytes, string Url, DateTimeOffset ExpiresAtUtc);

    private sealed class DeviceRecord
    {
        public required string DeviceId { get; init; }
        public required string Label { get; set; }
        public required string RemoteIp { get; set; }
        public required byte[] Salt { get; init; }
        public required byte[] TokenHash { get; init; }
        public required DateTimeOffset PairedAtUtc { get; init; }
        public required DateTimeOffset LastSeenUtc { get; set; }
        public bool IsConnected { get; set; }
        public bool Persistent { get; set; }
    }

    private sealed record PersistedDeviceRecord(
        string DeviceId,
        string Label,
        string RemoteIp,
        string SaltBase64,
        string TokenHashBase64,
        DateTimeOffset PairedAtUtc,
        DateTimeOffset LastSeenUtc);

    private sealed class IpAttemptState
    {
        public int FailedAttempts { get; set; }
        public DateTimeOffset? LockedUntilUtc { get; set; }
        public DateTimeOffset LastAttemptUtc { get; set; }
    }
}
