using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace ClaudeUsageWidgetProvider;

internal static class UpdateSecurity
{
    internal const string Repo = "arthercz/Best-AI-Quota-Monitor";
    internal static readonly string GitHubCli = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI", "gh.exe");

    internal static UpdateInfo? ParseRelease(string json, string architecture)
    {
        var node = JsonNode.Parse(json);
        if (node == null)
            return null;

        var tag = node["tag_name"]?.GetValue<string>() ?? "";
        if (!tag.StartsWith('v') || !Version.TryParse(tag[1..], out var parsed) ||
            parsed.Build < 0 || parsed.Revision >= 0 || tag != $"v{parsed}" ||
            architecture is not ("x64" or "arm64"))
            return null;
        var version = parsed.ToString();
        var assetName = $"ClaudeUsageWidget-win-{architecture}.exe";
        var checksumName = assetName + ".sha256";
        string? downloadUrl = null;
        string? checksumUrl = null;

        if (node["assets"] is JsonArray assets)
        {
            foreach (var asset in assets)
            {
                var name = asset?["name"]?.GetValue<string>();
                var url = asset?["browser_download_url"]?.GetValue<string>();
                if (name == assetName && IsTrustedAssetUrl(url, tag, assetName))
                    downloadUrl = url;
                else if (name == checksumName && IsTrustedAssetUrl(url, tag, checksumName))
                    checksumUrl = url;
            }
        }

        return new UpdateInfo
        {
            Version = version,
            DownloadUrl = downloadUrl ?? "",
            ChecksumUrl = checksumUrl ?? ""
        };
    }

    internal static bool VerifySha256(string filePath, string checksumText)
    {
        var expectedText = checksumText
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        if (expectedText is not { Length: 64 })
            return false;

        try
        {
            var expected = Convert.FromHexString(expectedText);
            using var stream = File.OpenRead(filePath);
            var actual = SHA256.HashData(stream);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static bool IsNewerVersion(string candidate, string current) =>
        Version.TryParse(candidate, out var candidateVersion) &&
        Version.TryParse(current, out var currentVersion) &&
        candidateVersion > currentVersion;

    internal static string BuildInstallerScript(
        UpdateInfo update,
        string currentExe,
        int currentPid,
        string tempExe,
        string checksumFile,
        string backupExe,
        string scriptPath)
    {
        var asset = Path.GetFileName(new Uri(update.DownloadUrl).AbsolutePath);
        var tag = "v" + update.Version;
        if (asset is not ("ClaudeUsageWidget-win-x64.exe" or "ClaudeUsageWidget-win-arm64.exe") ||
            !IsTrustedAssetUrl(update.DownloadUrl, tag, asset) ||
            !IsTrustedAssetUrl(update.ChecksumUrl, tag, asset + ".sha256"))
            throw new InvalidOperationException("Unexpected release assets.");

        return $$"""
            $ErrorActionPreference = 'Stop'
            $currentExe = {{PowerShellLiteral(currentExe)}}
            $tempExe = {{PowerShellLiteral(tempExe)}}
            $checksumFile = {{PowerShellLiteral(checksumFile)}}
            $backupExe = {{PowerShellLiteral(backupExe)}}
            $scriptPath = {{PowerShellLiteral(scriptPath)}}
            $stopped = $false
            $installed = $false

            try {
                Write-Host 'Downloading Claude Usage Widget...' -ForegroundColor Cyan
                $gh = {{PowerShellLiteral(GitHubCli)}}
                $env:GH_PROMPT_DISABLED = '1'
                & $gh release download {{PowerShellLiteral(tag)}} --repo github.com/{{Repo}} --pattern {{PowerShellLiteral(asset)}} --output $tempExe
                if ($LASTEXITCODE -ne 0) { throw 'Download failed.' }
                & $gh release download {{PowerShellLiteral(tag)}} --repo github.com/{{Repo}} --pattern {{PowerShellLiteral(asset + ".sha256")}} --output $checksumFile
                if ($LASTEXITCODE -ne 0) { throw 'Checksum download failed.' }

                $expected = ((Get-Content -Raw $checksumFile).Trim() -split '\s+')[0].ToUpperInvariant()
                if ($expected -notmatch '^[A-F0-9]{64}$') {
                    throw 'The release checksum is malformed.'
                }
                $actual = (Get-FileHash -Algorithm SHA256 $tempExe).Hash.ToUpperInvariant()
                if ($actual -ne $expected) {
                    throw 'The downloaded update failed SHA-256 verification.'
                }

                Copy-Item $currentExe $backupExe -Force
                Stop-Process -Id {{currentPid}} -Force
                $stopped = $true
                Start-Sleep -Milliseconds 500

                Copy-Item $tempExe $currentExe -Force
                $newProcess = Start-Process $currentExe -PassThru
                Start-Sleep -Seconds 2
                if ($newProcess.HasExited) {
                    throw 'The updated application exited during startup.'
                }
                $installed = $true
                Write-Host 'Update installed successfully.' -ForegroundColor Green
            }
            catch {
                if ($stopped -and (Test-Path $backupExe)) {
                    Copy-Item $backupExe $currentExe -Force
                    Start-Process $currentExe
                }
                Write-Error $_
            }
            finally {
                Remove-Item $tempExe, $checksumFile -Force -ErrorAction SilentlyContinue
                if ($installed) {
                    Remove-Item $backupExe -Force -ErrorAction SilentlyContinue
                }
                Remove-Item $scriptPath -Force -ErrorAction SilentlyContinue
            }
            """;
    }

    private static bool IsTrustedAssetUrl(string? value, string tag, string assetName) =>
        value == $"https://github.com/{Repo}/releases/download/{tag}/{assetName}";

    private static string PowerShellLiteral(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
