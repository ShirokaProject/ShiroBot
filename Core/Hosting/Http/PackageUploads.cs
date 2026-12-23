using ShiroBot.Update;

namespace ShiroBot.Hosting.Http;

/// <summary>Shared upload limits, staging paths and release asset checks for plugins and adapters.</summary>
internal static class PackageUploads
{
    public const long MaxBytes = 100L * 1024L * 1024L;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public static string GetPluginUploadRoot(string uploadId) => GetRoot("plugin_uploads", uploadId);
    public static string GetAdapterUploadRoot(string uploadId) => GetRoot("adapter_uploads", uploadId);
    public static string GetDataImportUploadRoot(string uploadId) => GetRoot("data_imports", uploadId);

    private static string GetRoot(string directory, string uploadId)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || uploadId.Any(ch => !char.IsAsciiLetterOrDigit(ch)))
            throw new InvalidOperationException("upload_id 无效。");

        return Path.Combine(Path.GetTempPath(), "ShiroBot", directory, uploadId);
    }

    public static bool TryNormalizeGitHubRepository(string? input, out string repository)
    {
        repository = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var value = input.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return false;

            value = uri.AbsolutePath.Trim('/');
            if (value.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) value = value[..^4];
        }

        value = value.Trim('/');
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return false;
        if (parts.Any(part => part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return false;

        repository = string.Join('/', parts);
        return true;
    }

    public static bool TryNormalizeGitHubAssetUrl(
        string? assetUrl,
        string? requestedAssetName,
        string? repository,
        out string normalizedUrl,
        out string assetName)
    {
        normalizedUrl = string.Empty;
        assetName = string.Empty;
        if (!Uri.TryCreate(assetUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;

        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(repository))
        {
            var expectedPrefix = "/" + repository.Trim('/') + "/releases/download/";
            if (!uri.AbsolutePath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        }

        var urlAssetName = Path.GetFileName(uri.AbsolutePath);
        if (!string.IsNullOrWhiteSpace(requestedAssetName) &&
            !string.Equals(Path.GetFileName(requestedAssetName), urlAssetName, StringComparison.OrdinalIgnoreCase))
            return false;
        assetName = urlAssetName;
        var extension = Path.GetExtension(assetName);
        if (!extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
            return false;

        normalizedUrl = uri.AbsoluteUri;
        return true;
    }

    public static bool TryNormalizeSha256(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var digest = value.Trim();
        if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) digest = digest[7..];
        if (digest.Length != 64 || digest.Any(ch => !char.IsAsciiHexDigit(ch))) return false;

        normalized = digest.ToLowerInvariant();
        return true;
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static void ScheduleCleanup(string uploadRoot)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(Lifetime).ConfigureAwait(false);
            TryDeleteDirectory(uploadRoot);
        });
    }
}

internal sealed record UploadConfirmRequest(bool Replace = false, bool Enable = true);
internal sealed record GitHubInstallRequest(
    string Repository = "",
    bool IncludePrerelease = false,
    string? AssetUrl = null,
    string? AssetName = null,
    string? AssetSha256 = null,
    PluginNativeAsset? NativeAsset = null);
