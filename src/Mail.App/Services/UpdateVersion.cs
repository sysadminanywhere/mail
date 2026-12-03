using System.Globalization;
using System.Reflection;

namespace Mail.App.Services;

public readonly record struct UpdateVersion(Version Version, int Build) : IComparable<UpdateVersion>
{
    private const int StableBuild = int.MaxValue;
    private const string BuildSeparator = "-main.";

    public static UpdateVersion Current { get; } = ReadCurrent();

    public string DisplayName => Build is 0 or StableBuild ? Version.ToString() : $"{Version}{BuildSeparator}{Build}";

    public int CompareTo(UpdateVersion other)
    {
        var versionComparison = Version.CompareTo(other.Version);
        return versionComparison != 0 ? versionComparison : Build.CompareTo(other.Build);
    }

    public static bool TryParseTag(string? tag, out UpdateVersion version)
    {
        version = default;
        if (tag is null || !tag.StartsWith('v'))
            return false;

        var parts = tag[1..].Split(BuildSeparator, 2, StringSplitOptions.None);
        if (!Version.TryParse(parts[0], out var number) || number.Build < 0 ||
            !string.Equals(number.ToString(3), parts[0], StringComparison.Ordinal))
            return false;

        var build = StableBuild;
        if (parts.Length == 2 &&
            (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out build) ||
             build <= 0 || build == StableBuild || build.ToString(CultureInfo.InvariantCulture) != parts[1]))
            return false;

        version = new UpdateVersion(number, build);
        return true;
    }

    private static UpdateVersion ReadCurrent()
    {
        var assembly = typeof(UpdateVersion).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+', 2)[0];
        var build = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "MailReleaseBuild")?.Value;

        var tag = build is null or "stable" or "0" ? $"v{version}" : $"v{version}{BuildSeparator}{build}";
        if (TryParseTag(tag, out var current))
            return build is null or "0" ? current with { Build = 0 } : current;

        var fallback = assembly.GetName().Version ?? new Version(0, 0, 0);
        return new UpdateVersion(new Version(fallback.Major, fallback.Minor, Math.Max(0, fallback.Build)), 0);
    }
}
