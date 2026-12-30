using System.Globalization;

namespace KnowledgeMcp.Sync;

/// <summary>
/// Hybrid Logical Clock (HLC) formatted as "{16-digit zero-padded UTC ms}:{6-digit counter}:{deviceId}"
/// so lexicographical order equals causal/total HLC order.
/// </summary>
public readonly record struct HlcTimestamp(long PhysicalMs, int Counter, string DeviceId) : IComparable<HlcTimestamp>
{
    public string Format()
        => string.Create(CultureInfo.InvariantCulture, $"{PhysicalMs:D16}:{Counter:D6}:{DeviceId}");

    public override string ToString() => Format();

    public int CompareTo(HlcTimestamp other)
    {
        var byMs = PhysicalMs.CompareTo(other.PhysicalMs);
        if (byMs != 0)
        {
            return byMs;
        }

        var byCounter = Counter.CompareTo(other.Counter);
        if (byCounter != 0)
        {
            return byCounter;
        }

        return string.Compare(DeviceId, other.DeviceId, StringComparison.Ordinal);
    }

    public static bool TryParse(string? raw, out HlcTimestamp parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var firstColon = raw.IndexOf(':');
        if (firstColon <= 0)
        {
            return false;
        }

        var secondColon = raw.IndexOf(':', firstColon + 1);
        if (secondColon <= firstColon + 1 || secondColon >= raw.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(raw.AsSpan(0, firstColon), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            || !int.TryParse(raw.AsSpan(firstColon + 1, secondColon - firstColon - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cnt)
            || ms < 0 || cnt < 0)
        {
            return false;
        }

        var dev = raw[(secondColon + 1)..].Trim();
        if (dev.Length == 0)
        {
            return false;
        }

        parsed = new HlcTimestamp(ms, cnt, dev);
        return true;
    }

    public static int CompareStrings(string? left, string? right)
    {
        var hasLeft = TryParse(left, out var l);
        var hasRight = TryParse(right, out var r);
        if (hasLeft && hasRight)
        {
            return l.CompareTo(r);
        }

        if (hasLeft)
        {
            return 1;
        }

        if (hasRight)
        {
            return -1;
        }

        return string.Compare(left ?? string.Empty, right ?? string.Empty, StringComparison.Ordinal);
    }
}

public sealed class HybridLogicalClock(string deviceId)
{
    private readonly Lock _lock = new();
    private readonly string _deviceId = string.IsNullOrWhiteSpace(deviceId) ? "local" : deviceId.Trim();
    private long _lastMs;
    private int _counter;

    public string DeviceId => _deviceId;

    public HlcTimestamp Next(DateTimeOffset? nowOverride = null)
    {
        var wallMs = (nowOverride ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        lock (_lock)
        {
            if (wallMs > _lastMs)
            {
                _lastMs = wallMs;
                _counter = 0;
            }
            else
            {
                _counter++;
            }

            return new HlcTimestamp(_lastMs, _counter, _deviceId);
        }
    }

    public HlcTimestamp Receive(HlcTimestamp remote, DateTimeOffset? nowOverride = null)
    {
        var wallMs = (nowOverride ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        lock (_lock)
        {
            if (wallMs > _lastMs && wallMs > remote.PhysicalMs)
            {
                _lastMs = wallMs;
                _counter = 0;
            }
            else if (_lastMs == remote.PhysicalMs)
            {
                _counter = Math.Max(_counter, remote.Counter) + 1;
            }
            else if (remote.PhysicalMs > _lastMs)
            {
                _lastMs = remote.PhysicalMs;
                _counter = remote.Counter + 1;
            }
            else
            {
                _counter++;
            }

            return new HlcTimestamp(_lastMs, _counter, _deviceId);
        }
    }
}
