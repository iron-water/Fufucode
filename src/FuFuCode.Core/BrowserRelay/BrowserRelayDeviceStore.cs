using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.BrowserRelay;

/// <summary>
/// 浏览器扩展与远程设备配对账本：
/// 支持 6 位一次性配对码（5 分钟有效、5 次错误锁定 1 分钟）换取持久可撤销设备令牌，
/// 磁盘仅存储令牌的 SHA-256 摘要，同时兼容旧版 4 位本地静态 PIN。
/// </summary>
public sealed class BrowserRelayDeviceStore
{
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan PairingCodeTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private sealed record ActiveCode(string Code, DateTimeOffset ExpiresUtc);
    private sealed record PersistedLedger(int Version, List<BrowserRelayDeviceRecord> Devices);

    private readonly string _ledgerPath;
    private readonly Lock _gate = new();
    private readonly List<BrowserRelayDeviceRecord> _devices = [];
    private ActiveCode? _activeCode;
    private int _failedAttempts;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;
    private string _legacyPin = string.Empty;
    private string _legacyToken = string.Empty;

    public BrowserRelayDeviceStore(AppDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var dir = Path.Combine(layout.Root, "browser-relay");
        Directory.CreateDirectory(dir);
        _ledgerPath = Path.Combine(dir, "devices.json");
        Load();
    }

    public string LedgerPath => _ledgerPath;

    /// <summary>配置兼容旧版外部浏览器桥的 4 位 PIN 与静态令牌。</summary>
    public void ConfigureLegacyCredentials(string? pin, string? token)
    {
        lock (_gate)
        {
            _legacyPin = NormalizeDigits(pin, 4);
            _legacyToken = (token ?? string.Empty).Trim();
        }
    }

    public string LegacyPin
    {
        get { lock (_gate) return _legacyPin; }
    }

    /// <summary>生成新的 6 位一次性配对码。</summary>
    public (string Code, DateTimeOffset ExpiresUtc) GeneratePairingCode(TimeSpan? ttl = null)
    {
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var expires = DateTimeOffset.UtcNow + (ttl ?? PairingCodeTtl);
        lock (_gate)
        {
            _activeCode = new(code, expires);
            _failedAttempts = 0;
            _lockedUntil = DateTimeOffset.MinValue;
        }
        return (code, expires);
    }

    public enum PairOutcomeKind { Success, LockedOut, InvalidCode }

    public sealed record PairOutcome(PairOutcomeKind Kind, string? Token, string? DeviceId, string? Error);

    /// <summary>
    /// 校验 6 位配对码或 4 位兼容 PIN。
    /// 6 位码成功即失效并签发新设备令牌；4 位 PIN 仅在本地兼容模式下返回既有静态令牌。
    /// </summary>
    public PairOutcome TryPair(string? rawCode, string? label, string? userAgent)
    {
        var trimmed = new string((rawCode ?? string.Empty).Where(char.IsDigit).ToArray());
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (now < _lockedUntil)
                return new(PairOutcomeKind.LockedOut, null, null, "配对尝试过多，请稍后再试。");

            if (_activeCode is { } current && now <= current.ExpiresUtc && trimmed.Length == 6 &&
                FixedEquals(trimmed, current.Code))
            {
                _activeCode = null;
                _failedAttempts = 0;
                var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                var deviceId = Guid.NewGuid().ToString("N")[..12];
                var record = new BrowserRelayDeviceRecord(
                    deviceId,
                    string.IsNullOrWhiteSpace(label) ? "Browser Extension" : label.Trim(),
                    string.IsNullOrWhiteSpace(userAgent) ? null : userAgent.Trim()[..Math.Min(userAgent.Trim().Length, 200)],
                    HashToken(token),
                    now,
                    now);
                _devices.Add(record);
                SaveLocked();
                return new(PairOutcomeKind.Success, token, deviceId, null);
            }

            if (trimmed.Length == 4 && _legacyPin.Length == 4 && FixedEquals(trimmed, _legacyPin))
            {
                _failedAttempts = 0;
                return new(PairOutcomeKind.Success, _legacyToken, "legacy-local", null);
            }

            if (++_failedAttempts >= MaxFailedAttempts)
            {
                _lockedUntil = now + LockoutDuration;
                _failedAttempts = 0;
                return new(PairOutcomeKind.LockedOut, null, null, "配对尝试过多，请稍后再试。");
            }

            return new(PairOutcomeKind.InvalidCode, null, null, "配对码或 PIN 不正确或已过期。");
        }
    }

    public bool AuthorizeToken(string? bearerToken, out string? deviceId)
    {
        deviceId = null;
        if (string.IsNullOrWhiteSpace(bearerToken)) return false;
        var token = bearerToken.Trim();
        lock (_gate)
        {
            if (_legacyToken.Length > 0 && FixedEquals(token, _legacyToken))
            {
                deviceId = "legacy-local";
                return true;
            }
            var hash = HashToken(token);
            for (var i = 0; i < _devices.Count; i++)
            {
                if (!FixedEquals(hash, _devices[i].TokenSha256)) continue;
                var now = DateTimeOffset.UtcNow;
                deviceId = _devices[i].DeviceId;
                if (now - _devices[i].LastSeenUtc > TimeSpan.FromMinutes(1))
                {
                    _devices[i] = _devices[i] with { LastSeenUtc = now };
                    SaveLocked();
                }
                return true;
            }
            return false;
        }
    }

    public IReadOnlyList<BrowserRelayDeviceRecord> ListDevices()
    {
        lock (_gate)
        {
            return _devices.Select(d => d with { TokenSha256 = "" }).ToArray();
        }
    }

    public bool RevokeDevice(string deviceId)
    {
        lock (_gate)
        {
            var removed = _devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)) > 0;
            if (removed) SaveLocked();
            return removed;
        }
    }

    public int RevokeAll()
    {
        lock (_gate)
        {
            var count = _devices.Count;
            if (count > 0)
            {
                _devices.Clear();
                SaveLocked();
            }
            return count;
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            _devices.Clear();
            if (!File.Exists(_ledgerPath)) return;
            try
            {
                var json = File.ReadAllText(_ledgerPath, Encoding.UTF8);
                var ledger = JsonSerializer.Deserialize<PersistedLedger>(json);
                if (ledger?.Devices is { Count: > 0 } loaded)
                    _devices.AddRange(loaded.Where(d => !string.IsNullOrWhiteSpace(d.DeviceId) && !string.IsNullOrWhiteSpace(d.TokenSha256)));
            }
            catch { }
        }
    }

    private void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_ledgerPath)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".devices.{Guid.NewGuid():N}.tmp");
        var json = JsonSerializer.Serialize(new PersistedLedger(1, [.. _devices]), JsonOptions);
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, _ledgerPath, overwrite: true);
    }

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static string NormalizeDigits(string? value, int length)
    {
        var digits = new string((value ?? string.Empty).Where(char.IsDigit).ToArray());
        return digits.Length == length ? digits : string.Empty;
    }

    private static bool FixedEquals(string left, string right)
    {
        if (left.Length != right.Length) return false;
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
