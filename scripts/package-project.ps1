param([string]$Root = (Split-Path $PSScriptRoot -Parent))
$ErrorActionPreference = 'Stop'
$rootPath = (Resolve-Path -LiteralPath $Root).Path.TrimEnd('\')
$version = (Get-Content -LiteralPath (Join-Path $rootPath 'VERSION') -Raw).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'VERSION must be a semantic version (x.y.z).' }

$outDir = Join-Path $rootPath 'output'
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$zipPath = Join-Path $outDir "NexaDesk-Project-$version.zip"
$tmpPath = Join-Path $outDir "NexaDesk-Project-$version.tmp.zip"
if ((Split-Path -Parent $zipPath) -ne $outDir) { throw 'Refusing to write the project archive outside output.' }
Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$excludedDirs = @('.git', '.codex', '.agents', 'node_modules', 'output', 'signing', 'dist', 'build')
$excludedFiles = @('server-url.txt', 'notify-token.txt', 'token.txt', 'desktop/build-config.json', 'server/config.json', 'server/.server-secret', 'cloudflare/.dev.vars')
$excludedExtensions = @('.pfx', '.jks', '.keystore', '.pem', '.key')
$archive = [System.IO.Compression.ZipFile]::Open($tmpPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
  $pending = [System.Collections.Generic.Stack[string]]::new()
  $pending.Push($rootPath)
  while ($pending.Count -gt 0) {
    $dir = $pending.Pop()
    foreach ($child in [System.IO.Directory]::GetDirectories($dir)) {
      $relDir = $child.Substring($rootPath.Length).TrimStart('\').Replace('\', '/')
      $parts = $relDir.Split('/')
      if ($parts | Where-Object { $excludedDirs -contains $_ }) { continue }
      if ($relDir -in @('desktop/www', 'desktop/node_modules', 'android-app/android', 'android-app/www', 'cloudflare/.wrangler')) { continue }
      $pending.Push($child)
    }
    foreach ($file in [System.IO.Directory]::GetFiles($dir)) {
      $rel = $file.Substring($rootPath.Length).TrimStart('\').Replace('\', '/')
      if ($excludedFiles -contains $rel) { continue }
      if ([IO.Path]::GetExtension($file).ToLowerInvariant() -in $excludedExtensions) { continue }
      if ($rel -like '*.before-force') { continue }
      [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file, $rel, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
  }
} catch {
  $archive.Dispose()
  Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue
  throw
}
$archive.Dispose()
Move-Item -LiteralPath $tmpPath -Destination $zipPath -Force
Write-Host "Complete source folder: $zipPath" -ForegroundColor Green
