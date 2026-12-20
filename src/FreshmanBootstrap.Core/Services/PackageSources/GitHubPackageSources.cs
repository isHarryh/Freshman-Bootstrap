using System.Text.Json;
using System.Text.RegularExpressions;
using FreshmanBootstrap.Core.Abstractions;
using FreshmanBootstrap.Core.Models;
using Serilog;

namespace FreshmanBootstrap.Core.Services.PackageSources;

internal static class GitHubReleaseParser
{
    public static ResolvedPackage? FindAsset(string json, string softwareId, string assetPattern)
    {
        using var document = JsonDocument.Parse(json);
        return FindAsset(document.RootElement, softwareId, new Regex(assetPattern, RegexOptions.IgnoreCase));
    }

    /// <summary>
    /// Returns the first matching asset across a release list, skipping drafts and prereleases.
    /// </summary>
    public static ResolvedPackage? FindAssetInReleases(string json, string softwareId, string assetPattern)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var regex = new Regex(assetPattern, RegexOptions.IgnoreCase);
        foreach (var release in root.EnumerateArray())
        {
            if (IsHidden(release))
            {
                continue;
            }

            var package = FindAsset(release, softwareId, regex);
            if (package is not null)
            {
                return package;
            }
        }

        return null;
    }

    private static bool IsHidden(JsonElement release)
    {
        return (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
            || (release.TryGetProperty("prerelease", out var prerelease) && prerelease.ValueKind == JsonValueKind.True);
    }

    private static ResolvedPackage? FindAsset(JsonElement release, string softwareId, Regex regex)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            if (!asset.TryGetProperty("name", out var nameElement))
            {
                continue;
            }

            var name = nameElement.GetString();
            if (name is null || !regex.IsMatch(name))
            {
                continue;
            }

            if (!asset.TryGetProperty("browser_download_url", out var urlElement))
            {
                continue;
            }

            var url = urlElement.GetString();
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var sha256 = asset.TryGetProperty("digest", out var digestElement)
                ? NormalizeDigest(digestElement.GetString())
                : null;

            return new ResolvedPackage(softwareId, ExtractVersionFromName(name, regex), name, url, sha256);
        }

        return null;
    }

    private static string ExtractVersionFromName(string name, Regex pattern)
    {
        var match = pattern.Match(name);
        if (match.Success && match.Groups["version"].Success)
        {
            return match.Groups["version"].Value;
        }

        return VersionNumber.TryParse(name, out var version) ? version.ToString() : name;
    }

    private static string? NormalizeDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        var separator = digest.IndexOf(':');
        return separator >= 0 ? digest[(separator + 1)..] : digest;
    }
}

public sealed class GitPackageSource : IPackageSource
{
    public string SoftwareId => Software.SoftwareIds.Git;

    public string DisplayName => Strings.Software.GitName;

    public async Task<ResolvedPackage?> ResolveAsync(IDownloadClient client, CancellationToken cancellationToken = default)
    {
        var json = await client.GetStringAsync(
            "https://api.github.com/repos/git-for-windows/git/releases/latest",
            cancellationToken);

        return ParseLatestRelease(json);
    }

    public static ResolvedPackage? ParseLatestRelease(string json)
    {
        return GitHubReleaseParser.FindAsset(
            json,
            Software.SoftwareIds.Git,
            @"^Git-(?<version>\d+(?:\.\d+)*)-64-bit\.exe$");
    }
}

public sealed class PowerShellPackageSource : IPackageSource
{
    // PowerShell 7.7 and later no longer publish win-x64.msi assets, so the 7.6 line is the newest
    // one that can be installed silently with msiexec.
    private const string AssetPattern = @"^PowerShell-(?<version>7\.6(?:\.\d+)*)-win-x64\.msi$";
    private const string ReleasesUrl = "https://api.github.com/repos/PowerShell/PowerShell/releases";
    private const int MaxReleasePages = 3;
    private const int ReleasesPerPage = 100;
    private const string FallbackVersion = "7.6.11";
    private const string FallbackSha256 = "630c66f5d33cc658b30a3d1df597da9a02324a8704f4a912d20a99a09ab9db87";

    private readonly ILogger _logger;

    public PowerShellPackageSource(ILogger? logger = null)
    {
        _logger = logger ?? Log.Logger;
    }

    public string SoftwareId => Software.SoftwareIds.PowerShell;

    public string DisplayName => Strings.Software.PowerShellName;

    public async Task<ResolvedPackage?> ResolveAsync(IDownloadClient client, CancellationToken cancellationToken = default)
    {
        try
        {
            for (var page = 1; page <= MaxReleasePages; page++)
            {
                var json = await client.GetStringAsync(
                    $"{ReleasesUrl}?per_page={ReleasesPerPage}&page={page}",
                    cancellationToken);

                var package = ParseReleasePage(json);
                if (package is not null)
                {
                    return package;
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.Warning(Strings.Prepare.PowerShellScanFailed, exception.Message);
            return CreateFallbackPackage();
        }

        _logger.Warning(Strings.Prepare.PowerShellFallback, FallbackVersion);
        return CreateFallbackPackage();
    }

    public static ResolvedPackage? ParseReleasePage(string json)
    {
        return GitHubReleaseParser.FindAssetInReleases(
            json,
            Software.SoftwareIds.PowerShell,
            AssetPattern);
    }

    private static ResolvedPackage CreateFallbackPackage()
    {
        var fileName = $"PowerShell-{FallbackVersion}-win-x64.msi";
        return new ResolvedPackage(
            Software.SoftwareIds.PowerShell,
            FallbackVersion,
            fileName,
            $"https://github.com/PowerShell/PowerShell/releases/download/v{FallbackVersion}/{fileName}",
            FallbackSha256);
    }
}
