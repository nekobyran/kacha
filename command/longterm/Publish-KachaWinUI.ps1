param([switch]$Queued)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
Set-Location -LiteralPath $root
$queue = 'D:/vibecoding/command/codexmax.exe'
$version = '1.1.0'
if (!$Queued) {
    & $queue build --release kacha Windows release "$version-win-x64" -- pwsh.exe -NoProfile -File $PSCommandPath -Queued
    exit $LASTEXITCODE
}
if (!$env:CODEXMAX_RELEASE_DIR) { throw '需要 CodexMax 发布目录' }
$env:CARGO_HOME = 'D:/vibecoding/sdk/rust/cargo-home'
$env:RUSTUP_HOME = 'D:/vibecoding/sdk/rust/rustup-home'
$env:Path = "D:/vibecoding/sdk/rust/rustup-home/toolchains/1.97.0-x86_64-pc-windows-msvc/bin;D:/vibecoding/sdk/dotnet;$env:Path"
$env:CARGO_TARGET_DIR = 'H:/vibecoding/kacha-target/winui'
$env:NUGET_PACKAGES = 'D:/vibecoding/sdk/nuget-packages'
$env:DOTNET_CLI_HOME = 'D:/vibecoding/sdk/dotnet-home'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_ROOT = 'D:/vibecoding/sdk/dotnet'
$env:DOTNET_PROCESSOR_COUNT = '5'
$release = $env:CODEXMAX_RELEASE_DIR -replace '^\\\\\?\\',''
$app = Join-Path $release 'kacha'
cargo.exe build --locked --release --manifest-path project/kacha-winui-rust/Cargo.toml -j 2
if ($LASTEXITCODE) { exit $LASTEXITCODE }
dotnet.exe publish ScreenshotCat/ScreenshotCat.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 --disable-build-servers -p:UseSharedCompilation=false -p:NuGetAudit=false -p:BaseIntermediateOutputPath="$env:CARGO_TARGET_DIR/obj/" -p:BaseOutputPath="$env:CARGO_TARGET_DIR/bin/" -o $app -m:5
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$built = "$env:CARGO_TARGET_DIR/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64"
Copy-Item -Path "$built/*.xbf","$built/kacha.pri" -Destination $app -Force
Copy-Item -Path "$built/Assets" -Destination $app -Recurse -Force
foreach ($name in 'kacha.exe','kacha_winui.dll','kacha.pri','App.xbf','Assets/AppIcon.ico') {
    if (!(Test-Path -LiteralPath "$app/$name")) { throw "发布文件缺失 $name" }
}
[IO.Compression.ZipFile]::CreateFromDirectory($app, "$release/kacha-v$version-win-x64.zip")
