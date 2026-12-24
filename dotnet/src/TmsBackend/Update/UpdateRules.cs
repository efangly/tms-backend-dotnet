using System.Globalization;

namespace TmsBackend.Update;

/// <summary>
/// A release version MAJOR.MINOR.PATCH (internal/updater/semver.go). "dev",
/// git-describe output and suffixed tags are rejected, so such builds never
/// update and are never offered as an update.
/// </summary>
public readonly record struct SemVer(int Major, int Minor, int Patch) : IComparable<SemVer>
{
    public static bool TryParse(string? text, out SemVer version)
    {
        version = default;
        var s = (text ?? "").Trim();
        if (s.StartsWith('v'))
            s = s[1..];
        var parts = s.Split('.');
        if (parts.Length != 3)
            return false;
        Span<int> n = stackalloc int[3];
        for (var i = 0; i < 3; i++)
        {
            var p = parts[i];
            if ((p.Length > 1 && p[0] == '0') || !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out n[i]))
                return false;
        }
        version = new SemVer(n[0], n[1], n[2]);
        return true;
    }

    public int CompareTo(SemVer other) =>
        (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
}

/// <summary>A daily HH:MM-HH:MM range in local time, which may cross midnight.</summary>
public sealed record UpdateWindow(TimeOnly? From, TimeOnly? To)
{
    public const string Default = "03:00-05:00";

    public static UpdateWindow Always { get; } = new(null, null);

    /// <summary>"always" means any time.</summary>
    public static bool TryParse(string text, out UpdateWindow window)
    {
        window = Always;
        text = text.Trim();
        if (text.Equals("always", StringComparison.OrdinalIgnoreCase))
            return true;
        var parts = text.Split('-');
        if (parts.Length != 2 || !Clock(parts[0], out var from) || !Clock(parts[1], out var to) || from == to)
            return false;
        window = new UpdateWindow(from, to);
        return true;

        static bool Clock(string s, out TimeOnly t) =>
            TimeOnly.TryParseExact(s.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
    }

    public bool Contains(DateTime local)
    {
        if (From is not { } from || To is not { } to)
            return true;
        var now = TimeOnly.FromDateTime(local);
        return from < to ? now >= from && now < to : now >= from || now < to;
    }

    public override string ToString() => From is { } f && To is { } t
        ? string.Create(CultureInfo.InvariantCulture, $"{f:HH\\:mm}-{t:HH\\:mm}")
        : "any time";
}
