using System.Reflection;

namespace Mail.App.Services;

public readonly record struct UpdateVersion(Version Version) : IComparable<UpdateVersion>
{
    public static UpdateVersion Current { get; } = ReadCurrent();

    public string DisplayName => Version.ToString();

    public int CompareTo(UpdateVersion other) => Version.CompareTo(other.Version);

    public static bool TryParseTag(string? tag, out UpdateVersion version)
    {
        version = default;
        if (tag is null || !tag.StartsWith('v'))
            return false;

        var value = tag[1..];
        if (!Version.TryParse(value, out var number) || number.Build < 0 ||
            !string.Equals(number.ToString(3), value, StringComparison.Ordinal))
            return false;

        version = new UpdateVersion(number);
        return true;
    }

    private static UpdateVersion ReadCurrent()
    {
        var assembly = typeof(UpdateVersion).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion;
        if (TryParseTag($"v{version}", out var current))
            return current;

        var fallback = assembly.GetName().Version ?? new Version(0, 0, 0);
        return new UpdateVersion(new Version(fallback.Major, fallback.Minor, Math.Max(0, fallback.Build)));
    }
}
