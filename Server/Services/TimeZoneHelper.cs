using System.Globalization;
using System.Text.RegularExpressions;

namespace EbiFetch.Server.Services;

public sealed record TimeZoneOption(string Id, string Label, TimeSpan BaseUtcOffset);

/// <summary>
/// Cross-platform timezone lookup and formatting helper supporting system IANA/Windows IDs
/// as well as fixed UTC±HH:MM offsets (for minimal Docker containers without tzdata).
/// </summary>
public static partial class TimeZoneHelper
{
    public const string UtcId = "UTC";

    [GeneratedRegex(@"^UTC([+-])(\d{2}):(\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex FixedOffsetRegex();

    private static readonly Lazy<IReadOnlyList<TimeZoneOption>> CachedOptions = new(BuildOptions);

    public static IReadOnlyList<TimeZoneOption> GetOptions() => CachedOptions.Value;

    public static string? NormalizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        string trimmed = id.Trim();
        if (trimmed.Equals(UtcId, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Etc/UTC", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Etc/GMT", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("GMT", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("UTC+00:00", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("UTC-00:00", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var match = FixedOffsetRegex().Match(trimmed);
        if (match.Success && TryParseOffsetMatch(match, out TimeSpan offset))
        {
            return offset == TimeSpan.Zero ? null : FormatOffset(offset);
        }

        return trimmed;
    }

    public static bool TryResolve(string? id, out TimeZoneInfo timeZone)
    {
        string? norm = NormalizeId(id);
        if (norm is null)
        {
            timeZone = TimeZoneInfo.Utc;
            return true;
        }

        var match = FixedOffsetRegex().Match(norm);
        if (match.Success && TryParseOffsetMatch(match, out TimeSpan offset))
        {
            string label = FormatOffset(offset);
            timeZone = TimeZoneInfo.CreateCustomTimeZone(label, offset, label, label);
            return true;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(norm, out TimeZoneInfo? found))
        {
            timeZone = found;
            return true;
        }

        timeZone = TimeZoneInfo.Utc;
        return false;
    }

    public static TimeZoneInfo Resolve(string? id) =>
        TryResolve(id, out var tz) ? tz : TimeZoneInfo.Utc;

    public static string FormatOffset(TimeSpan offset)
    {
        char sign = offset < TimeSpan.Zero ? '-' : '+';
        TimeSpan abs = offset.Duration();
        return $"UTC{sign}{abs.Hours:D2}:{abs.Minutes:D2}";
    }

    public static string FromOffsetMinutes(int offsetMinutes)
    {
        int clamped = Math.Clamp(offsetMinutes, -12 * 60, 14 * 60);
        return clamped == 0 ? UtcId : FormatOffset(TimeSpan.FromMinutes(clamped));
    }

    public static string FormatShortZone(TimeZoneInfo tz, DateTimeOffset at)
    {
        if (tz.Equals(TimeZoneInfo.Utc))
        {
            return UtcId;
        }

        if (tz.Id.Contains('/') || tz.Id.StartsWith(UtcId, StringComparison.OrdinalIgnoreCase))
        {
            return tz.Id;
        }

        string name = tz.IsDaylightSavingTime(at) ? tz.DaylightName : tz.StandardName;
        return string.IsNullOrWhiteSpace(name) ? tz.Id : name;
    }

    public static string FormatTimestamp(DateTimeOffset utc, TimeZoneInfo tz, string format, bool includeZone = false)
    {
        DateTimeOffset converted = TimeZoneInfo.ConvertTime(utc, tz);
        string formatted = converted.ToString(format, CultureInfo.InvariantCulture);
        return includeZone ? $"{formatted} {FormatShortZone(tz, utc)}" : formatted;
    }

    public static bool TryParseLogBatchTimestamp(string? raw, out DateTimeOffset utc) =>
        DateTimeOffset.TryParseExact(
            raw,
            "yyyyMMdd-HHmmss-fff",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out utc);

    private static bool TryParseOffsetMatch(Match match, out TimeSpan offset)
    {
        int hours = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        int minutes = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        if (hours > 14 || minutes > 59 || (hours == 14 && minutes > 0))
        {
            offset = TimeSpan.Zero;
            return false;
        }

        offset = new TimeSpan(hours, minutes, 0);
        if (match.Groups[1].Value == "-")
        {
            offset = -offset;
        }
        return true;
    }

    private static IReadOnlyList<TimeZoneOption> BuildOptions()
    {
        var list = new List<TimeZoneOption>
        {
            new(UtcId, "(UTC+00:00) UTC", TimeSpan.Zero)
        };

        var systemZones = TimeZoneInfo.GetSystemTimeZones();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { UtcId };
        var extras = new List<TimeZoneOption>();

        foreach (var tz in systemZones)
        {
            if (tz.Id.Equals(UtcId, StringComparison.OrdinalIgnoreCase) ||
                tz.Id.StartsWith("Etc/", StringComparison.OrdinalIgnoreCase) ||
                tz.Id.StartsWith("SystemV/", StringComparison.OrdinalIgnoreCase) ||
                tz.Id.StartsWith("posix/", StringComparison.OrdinalIgnoreCase) ||
                tz.Id.StartsWith("right/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!seen.Add(tz.Id))
            {
                continue;
            }

            string label = tz.DisplayName.Contains(tz.Id, StringComparison.OrdinalIgnoreCase)
                ? tz.DisplayName
                : $"{tz.DisplayName} — {tz.Id}";
            if (!label.StartsWith("(UTC", StringComparison.OrdinalIgnoreCase))
            {
                label = $"({FormatOffset(tz.BaseUtcOffset)}) {label}";
            }

            extras.Add(new TimeZoneOption(tz.Id, label, tz.BaseUtcOffset));
        }

        // Fallback for stripped Linux containers without tzdata installed.
        if (extras.Count == 0)
        {
            for (int h = -12; h <= 14; h++)
            {
                if (h == 0) continue;
                var off = TimeSpan.FromHours(h);
                string id = FormatOffset(off);
                extras.Add(new TimeZoneOption(id, id, off));
            }
        }

        extras.Sort((a, b) =>
        {
            int cmp = a.BaseUtcOffset.CompareTo(b.BaseUtcOffset);
            return cmp != 0 ? cmp : string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase);
        });

        list.AddRange(extras);
        return list;
    }
}
