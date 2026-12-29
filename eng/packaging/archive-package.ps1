param([Parameter(Mandatory)][string]$PackageRoot, [Parameter(Mandatory)][string]$Destination,
  [string]$ManifestName = 'integrity-native.sha256.json')
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($ManifestName) -or $ManifestName -match '[\\/:*?"<>|]') { throw "Unsupported manifest name: $ManifestName" }
$root = (Resolve-Path -LiteralPath $PackageRoot).Path
$destinationPath = [IO.Path]::GetFullPath($Destination)
if ($destinationPath.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Archive destination must be outside the package tree.'
}
$manifestPath = Join-Path $root $ManifestName
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.format -ne 1) { throw 'Unsupported integrity manifest.' }
$expected = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
foreach ($item in $manifest.files) {
    $relative = [string]$item.path
    if ($relative -match '(^/|^[A-Za-z]:|(^|/)\.\.(/|$)|\\|:)' -or [string]::IsNullOrWhiteSpace($relative) -or $expected.ContainsKey($relative)) {
        throw "Unsafe or duplicate manifest entry: $relative"
    }
    $expected[$relative] = [string]$item.sha256
}

if (!('FuFuCodeFastArchiveBuilder' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

public static class FuFuCodeFastArchiveBuilder
{
    public static int CreateVerifiedZip(
        string packageRoot,
        string destinationPath,
        string manifestName,
        Dictionary<string, string> expected)
    {
        var rootFull = Path.GetFullPath(packageRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var manifestPath = Path.Combine(rootFull, manifestName);
        var manifestHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(manifestPath))).ToLowerInvariant();
        var temporary = destinationPath + "." + Guid.NewGuid().ToString("N") + ".partial";
        var copied = 0;
        var buffer = new byte[256 * 1024];

        try
        {
            using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
            {
                var pendingDirs = new Stack<string>();
                pendingDirs.Push(rootFull);
                while (pendingDirs.Count > 0)
                {
                    var currentDir = pendingDirs.Pop();
                    foreach (var subDir in Directory.EnumerateDirectories(currentDir))
                    {
                        if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("Package link rejected: " + subDir);
                        pendingDirs.Push(subDir);
                    }
                    foreach (var fullPath in Directory.EnumerateFiles(currentDir))
                    {
                        if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("Package link rejected: " + fullPath);

                        var relative = fullPath.Substring(rootFull.Length + 1).Replace('\\', '/');
                        var isManifest = string.Equals(relative, manifestName, StringComparison.Ordinal);
                        if (!isManifest && !expected.ContainsKey(relative))
                            throw new InvalidDataException("Unmanifested file: " + relative);

                        using var input = File.Open(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var entryStream = archive.CreateEntry(relative, CompressionLevel.Optimal).Open();
                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            entryStream.Write(buffer, 0, read);
                            hasher.AppendData(buffer, 0, read);
                        }
                        var hash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                        if (isManifest)
                        {
                            if (!string.Equals(hash, manifestHash, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Integrity manifest changed during archiving.");
                        }
                        else
                        {
                            if (!string.Equals(hash, expected[relative], StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Source changed or hash mismatch: " + relative);
                            copied++;
                        }
                    }
                }
            }

            if (copied != expected.Count)
                throw new InvalidDataException("Missing manifested files.");

            File.Move(temporary, destinationPath, overwrite: true);
            return copied;
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch { }
            }
        }
    }
}
'@
}

$copied = [FuFuCodeFastArchiveBuilder]::CreateVerifiedZip($root, $destinationPath, $ManifestName, $expected)
Write-Output "PASS archive: $copied file hashes verified; $destinationPath"
