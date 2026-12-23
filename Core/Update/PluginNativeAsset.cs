using ShiroBot.Plugins.Loading;

namespace ShiroBot.Update;

/// <summary>Optional companion pinned to the primary asset's repository, release and SHA-256.</summary>
internal sealed record PluginNativeAsset(string Url, string Digest)
{
    internal string Validate(string primaryUrl)
    {
        if (!Uri.TryCreate(primaryUrl, UriKind.Absolute, out var primary) ||
            primary.Scheme != Uri.UriSchemeHttps || primary.Host != "github.com" ||
            !primary.IsDefaultPort || primary.UserInfo.Length != 0 ||
            !primary.AbsolutePath.Contains("/releases/download/", StringComparison.Ordinal) ||
            !Uri.TryCreate(Url, UriKind.Absolute, out var companion) ||
            !PluginNativeBundle.IsArchive(Path.GetFileName(companion.AbsolutePath)) ||
            new Uri(primary, Path.GetFileName(companion.AbsolutePath)).AbsoluteUri != companion.AbsoluteUri)
            throw new InvalidOperationException("native.zip 必须与插件主包来自同一个 GitHub Release。");

        if (Digest is not { Length: 71 } || !Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
            !Digest[7..].All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("native.zip 缺少有效的 SHA-256 摘要。");
        return Digest[7..].ToLowerInvariant();
    }
}
