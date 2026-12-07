using System.Globalization;

namespace Sherlock.MCP.Runtime.ProjectAssets;

public static class TargetFrameworkNames
{
    private static readonly Version ZeroVersion = new(0, 0, 0, 0);
    private static readonly Version NetStandard21 = new(2, 1, 0, 0);
    private static readonly Version NetStandard20 = new(2, 0, 0, 0);
    private static readonly Version NetStandard16 = new(1, 6, 0, 0);
    private static readonly Version NetStandard13 = new(1, 3, 0, 0);
    private static readonly Version NetStandard12 = new(1, 2, 0, 0);
    private static readonly Version NetStandard11 = new(1, 1, 0, 0);
    private static readonly Version NetCoreApp30 = new(3, 0, 0, 0);
    private static readonly Version NetCoreApp20 = new(2, 0, 0, 0);
    private static readonly Version NetCoreApp10 = new(1, 0, 0, 0);
    private static readonly Version NetFx461 = new(4, 6, 1, 0);
    private static readonly Version NetFx460 = new(4, 6, 0, 0);
    private static readonly Version NetFx451 = new(4, 5, 1, 0);
    private static readonly Version NetFx450 = new(4, 5, 0, 0);
    private static readonly Version WindowsDefaultPlatformVersion = new(7, 0, 0, 0);

    internal enum TfmFamily
    {
        NetCore,
        NetCoreApp,
        NetStandard,
        NetFramework,
        Unknown
    }

    internal readonly record struct ParsedTfm(
        TfmFamily Family,
        Version Version,
        string? Platform = null,
        Version? PlatformVersion = null,
        string? Profile = null)
    {
        public bool HasPlatform => Platform is not null;
    }

    public static string? ToShortName(string? frameworkName)
    {
        if (string.IsNullOrWhiteSpace(frameworkName)) return null;

        var parts = frameworkName.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var versionPart = parts.FirstOrDefault(part => part.StartsWith("Version=", StringComparison.OrdinalIgnoreCase));
        if (versionPart is null) return null;
        if (!Version.TryParse(versionPart["Version=".Length..].TrimStart('v', 'V'), out var version)) return null;

        return parts[0].ToUpperInvariant() switch
        {
            ".NETCOREAPP" when version.Major >= 5 => $"net{version.Major}.{version.Minor}",
            ".NETCOREAPP" => $"netcoreapp{version.Major}.{version.Minor}",
            ".NETSTANDARD" => $"netstandard{version.Major}.{version.Minor}",
            ".NETFRAMEWORK" => "net" + string.Concat(Components(version).Select(c => c.ToString(CultureInfo.InvariantCulture))),
            _ => null
        };
    }

    public static string? BestMatch(IEnumerable<string> aliases, string shortName)
    {
        var candidates = aliases.ToArray();
        return candidates.FirstOrDefault(alias => alias.Equals(shortName, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(alias => alias.StartsWith(shortName + "-", StringComparison.OrdinalIgnoreCase));
    }

    public static string? AliasForTargetKey(IEnumerable<string> aliases, string framework)
    {
        var list = aliases as IReadOnlyList<string> ?? aliases.ToArray();
        var exact = list.FirstOrDefault(alias => framework.Equals(alias, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        return list
            .Where(alias => IsUnversionedPlatformAliasMatch(alias, framework))
            .OrderByDescending(alias => alias.Length)
            .FirstOrDefault();
    }

    internal static ParsedTfm Parse(string? tfm)
    {
        if (string.IsNullOrWhiteSpace(tfm))
            return new ParsedTfm(TfmFamily.Unknown, ZeroVersion);

        var trimmed = tfm.Trim();
        var dash = trimmed.IndexOf('-');
        var basePart = dash < 0 ? trimmed.AsSpan() : trimmed.AsSpan(0, dash);
        var suffixPart = dash < 0 ? ReadOnlySpan<char>.Empty : trimmed.AsSpan(dash + 1);
        if (dash >= 0 && suffixPart.IsEmpty)
            return new ParsedTfm(TfmFamily.Unknown, ZeroVersion);

        if (basePart.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase))
        {
            return dash < 0 && TryParseStrictVersion(basePart["netstandard".Length..], requireDot: true, out var version)
                ? new ParsedTfm(TfmFamily.NetStandard, version)
                : new ParsedTfm(TfmFamily.Unknown, ZeroVersion);
        }

        if (basePart.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase))
        {
            return dash < 0 && TryParseStrictVersion(basePart["netcoreapp".Length..], requireDot: true, out var version)
                ? new ParsedTfm(TfmFamily.NetCoreApp, version)
                : new ParsedTfm(TfmFamily.Unknown, ZeroVersion);
        }

        if (basePart.StartsWith("net", StringComparison.OrdinalIgnoreCase))
            return ParseNetFamily(basePart[3..], dash >= 0, suffixPart);

        return new ParsedTfm(TfmFamily.Unknown, ZeroVersion);
    }

    internal static string? PickBest(IEnumerable<string> availableTfms)
    {
        var list = availableTfms as IReadOnlyList<string> ?? availableTfms.ToArray();
        if (list.Count == 0)
            return null;

        return list
            .Select(raw => (Raw: raw, Parsed: Parse(raw)))
            .OrderBy(t => BestTier(t.Parsed))
            .ThenByDescending(t => t.Parsed.Version)
            .ThenByDescending(t => t.Parsed.Profile is null ? 1 : 0)
            .ThenByDescending(t => t.Parsed.PlatformVersion ?? ZeroVersion)
            .ThenBy(t => t.Raw, StringComparer.OrdinalIgnoreCase)
            .First().Raw;
    }

    internal static string? PickCompatible(IEnumerable<string> availableTfms, string requested) =>
        OrderCompatible(availableTfms, requested).FirstOrDefault();

    internal static string[] OrderCompatible(IEnumerable<string> availableTfms, string requested)
    {
        var list = availableTfms as IReadOnlyList<string> ?? availableTfms.ToArray();
        if (list.Count == 0 || string.IsNullOrWhiteSpace(requested))
            return [];

        var target = Parse(requested);
        return list
            .Select(raw => (
                Raw: raw,
                IsExact: raw.Equals(requested, StringComparison.OrdinalIgnoreCase),
                Parsed: Parse(raw)))
            .Where(t => t.IsExact || IsCompatible(t.Parsed, target))
            .OrderByDescending(t => t.IsExact ? 1 : 0)
            .ThenByDescending(t => CompatibilityFamilyRank(t.Parsed.Family, target.Family))
            .ThenByDescending(t => t.Parsed.Version)
            .ThenByDescending(t => target.HasPlatform && t.Parsed.HasPlatform ? 1 : 0)
            .ThenByDescending(t => t.Parsed.PlatformVersion ?? ZeroVersion)
            .ThenByDescending(t => t.Parsed.Profile is null ? 1 : 0)
            .ThenBy(t => t.Raw, StringComparer.OrdinalIgnoreCase)
            .Select(t => t.Raw)
            .ToArray();
    }

    internal static bool IsCompatible(string availableTfm, string targetTfm)
    {
        if (availableTfm.Equals(targetTfm, StringComparison.OrdinalIgnoreCase))
            return true;

        return IsCompatible(Parse(availableTfm), Parse(targetTfm));
    }

    internal static bool IsCompatible(ParsedTfm available, ParsedTfm target)
    {
        if (available.Family == TfmFamily.Unknown || target.Family == TfmFamily.Unknown)
            return false;

        if (!IsPlatformCompatible(available, target))
            return false;

        return target.Family switch
        {
            TfmFamily.NetCore => available.Family switch
            {
                TfmFamily.NetCore => available.Version <= target.Version,
                TfmFamily.NetCoreApp => true,
                TfmFamily.NetStandard => available.Version <= NetStandard21,
                _ => false
            },
            TfmFamily.NetCoreApp => available.Family switch
            {
                TfmFamily.NetCoreApp => available.Version <= target.Version,
                TfmFamily.NetStandard => MaxNetStandardForNetCoreApp(target.Version) is { } maxStd && available.Version <= maxStd,
                _ => false
            },
            TfmFamily.NetStandard => available.Family == TfmFamily.NetStandard && available.Version <= target.Version,
            TfmFamily.NetFramework => available.Family switch
            {
                TfmFamily.NetFramework => available.Version <= target.Version && IsProfileCompatible(available.Profile, target.Profile),
                TfmFamily.NetStandard => target.Profile is null
                    && MaxNetStandardForNetFramework(target.Version) is { } maxStd
                    && available.Version <= maxStd,
                _ => false
            },
            _ => false
        };
    }

    private static ParsedTfm ParseNetFamily(ReadOnlySpan<char> rest, bool hasSuffix, ReadOnlySpan<char> suffix)
    {
        if (IsFrameworkStyleDigits(rest))
        {
            var version = ParseFrameworkStyleVersion(rest);
            return TryParseFrameworkProfile(hasSuffix, suffix, out var profile)
                ? new ParsedTfm(TfmFamily.NetFramework, version, Profile: profile)
                : new ParsedTfm(TfmFamily.Unknown, ZeroVersion);
        }

        if (!TryParseStrictVersion(rest, requireDot: true, out var parsedVersion))
            return new ParsedTfm(TfmFamily.Unknown, ZeroVersion);

        if (parsedVersion.Major >= 5)
        {
            if (!hasSuffix)
                return new ParsedTfm(TfmFamily.NetCore, parsedVersion);

            return TryParsePlatform(suffix, out var platform, out var platformVersion)
                ? new ParsedTfm(TfmFamily.NetCore, parsedVersion, platform, platformVersion)
                : new ParsedTfm(TfmFamily.Unknown, ZeroVersion);
        }

        if (parsedVersion.Major is >= 1 and <= 4)
        {
            return TryParseFrameworkProfile(hasSuffix, suffix, out var profile)
                ? new ParsedTfm(TfmFamily.NetFramework, parsedVersion, Profile: profile)
                : new ParsedTfm(TfmFamily.Unknown, ZeroVersion);
        }

        return new ParsedTfm(TfmFamily.Unknown, ZeroVersion);
    }

    private static bool TryParseFrameworkProfile(bool hasSuffix, ReadOnlySpan<char> suffix, out string? profile)
    {
        profile = null;
        if (!hasSuffix)
            return true;

        if (suffix.Equals("full", StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var ch in suffix)
        {
            if (!char.IsAsciiLetter(ch))
                return false;
        }

        profile = suffix.ToString().ToLowerInvariant();
        return true;
    }

    private static bool TryParsePlatform(ReadOnlySpan<char> suffix, out string platform, out Version? platformVersion)
    {
        platform = string.Empty;
        platformVersion = null;

        var versionStart = 0;
        while (versionStart < suffix.Length && char.IsAsciiLetter(suffix[versionStart]))
            versionStart++;

        if (versionStart == 0)
            return false;

        platform = suffix[..versionStart].ToString().ToLowerInvariant();
        if (versionStart == suffix.Length)
            return true;

        return TryParseStrictVersion(suffix[versionStart..], requireDot: false, out platformVersion);
    }

    private static bool IsUnversionedPlatformAliasMatch(string alias, string framework)
    {
        if (framework.Length <= alias.Length || !framework.StartsWith(alias, StringComparison.OrdinalIgnoreCase))
            return false;

        var parsed = Parse(alias);
        if (parsed.Family != TfmFamily.NetCore || !parsed.HasPlatform || parsed.PlatformVersion is not null)
            return false;

        return TryParseStrictVersion(framework.AsSpan(alias.Length), requireDot: false, out _);
    }

    private static bool IsPlatformCompatible(ParsedTfm available, ParsedTfm target)
    {
        if (!available.HasPlatform)
            return true;

        if (!target.HasPlatform || !available.Platform!.Equals(target.Platform, StringComparison.OrdinalIgnoreCase))
            return false;

        if (available.PlatformVersion is null)
            return true;

        if (target.PlatformVersion is not null)
            return available.PlatformVersion <= target.PlatformVersion;

        return available.Platform.Equals("windows", StringComparison.OrdinalIgnoreCase)
            && available.PlatformVersion <= WindowsDefaultPlatformVersion;
    }

    private static bool IsProfileCompatible(string? availableProfile, string? targetProfile)
    {
        if (availableProfile is null)
            return targetProfile is null;

        if (targetProfile is null)
            return availableProfile.Equals("client", StringComparison.OrdinalIgnoreCase);

        return availableProfile.Equals(targetProfile, StringComparison.OrdinalIgnoreCase);
    }

    private static int BestTier(ParsedTfm parsed) => parsed.Family switch
    {
        TfmFamily.NetCore when !parsed.HasPlatform => 0,
        TfmFamily.NetCoreApp => 1,
        TfmFamily.NetStandard => 2,
        TfmFamily.NetCore => 3,
        TfmFamily.NetFramework => 4,
        _ => 5
    };

    private static int CompatibilityFamilyRank(TfmFamily available, TfmFamily target)
    {
        if (available == target)
            return 3;

        return available switch
        {
            TfmFamily.NetCore or TfmFamily.NetCoreApp => 2,
            TfmFamily.NetStandard => 1,
            _ => 0
        };
    }

    private static Version? MaxNetStandardForNetCoreApp(Version version)
    {
        if (version >= NetCoreApp30) return NetStandard21;
        if (version >= NetCoreApp20) return NetStandard20;
        if (version >= NetCoreApp10) return NetStandard16;
        return null;
    }

    private static Version? MaxNetStandardForNetFramework(Version version)
    {
        if (version >= NetFx461) return NetStandard20;
        if (version >= NetFx460) return NetStandard13;
        if (version >= NetFx451) return NetStandard12;
        if (version >= NetFx450) return NetStandard11;
        return null;
    }

    private static bool IsFrameworkStyleDigits(ReadOnlySpan<char> rest)
    {
        if (rest.Length is < 1 or > 3)
            return false;

        foreach (var ch in rest)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }

        return rest[0] is >= '1' and <= '4';
    }

    private static Version ParseFrameworkStyleVersion(ReadOnlySpan<char> rest)
    {
        var major = rest[0] - '0';
        if (rest.Length == 1)
            return new Version(major, 0, 0, 0);

        var minor = rest[1] - '0';
        var build = rest.Length == 3 ? rest[2] - '0' : 0;
        return new Version(major, minor, build, 0);
    }

    private static bool TryParseStrictVersion(ReadOnlySpan<char> text, bool requireDot, out Version version)
    {
        version = ZeroVersion;
        if (text.IsEmpty || text[0] == '.' || text[^1] == '.')
            return false;

        var hasDot = false;
        var prevDot = false;
        foreach (var ch in text)
        {
            if (ch == '.')
            {
                if (prevDot)
                    return false;
                hasDot = true;
                prevDot = true;
            }
            else if (char.IsAsciiDigit(ch))
            {
                prevDot = false;
            }
            else
            {
                return false;
            }
        }

        if (!hasDot)
        {
            if (requireDot || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var major))
                return false;

            version = new Version(major, 0, 0, 0);
            return true;
        }

        if (!Version.TryParse(text, out var parsed))
            return false;

        version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
        return true;
    }

    private static IEnumerable<int> Components(Version version)
    {
        yield return version.Major;
        yield return Math.Max(0, version.Minor);
        if (version.Build > 0) yield return version.Build;
    }
}
