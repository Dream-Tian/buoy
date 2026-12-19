param(
    [string]$Version = "",
    [string]$InnoCompiler = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "src\TokenFloatCross.Desktop\TokenFloatCross.Desktop.csproj"

if (-not $Version) {
    $xml = [xml](Get-Content -LiteralPath $project -Raw)
    $Version = @($xml.Project.PropertyGroup.Version)[0]
}
if (-not $Version) { throw "无法从 csproj 读取版本号" }

$publish = Join-Path $root "artifacts\windows-publish"
Remove-Item -Recurse -Force $publish -ErrorAction SilentlyContinue
& dotnet publish $project -c Release -r win-x64 --self-contained true -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }

if (-not $InnoCompiler) {
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
        ((Get-Command iscc.exe -ErrorAction SilentlyContinue | Select-Object -First 1).Source)
    )
    $InnoCompiler = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
}
if (-not $InnoCompiler) {
    throw "找不到 Inno Setup 6 的 ISCC.exe。请先安装 Inno Setup 6，或用 -InnoCompiler 指定路径。"
}

$iss = Join-Path $root "installer\Buoy.iss"
$output = Join-Path $root "artifacts"
& $InnoCompiler "/DAppVersion=$Version" "/DAppBuildDir=$publish" "/DOutputDir=$output" $iss
if ($LASTEXITCODE -ne 0) { throw "Inno Setup 编译失败" }

$installer = Join-Path $output "Buoy-Setup-$Version.exe"
if (-not (Test-Path -LiteralPath $installer)) { throw "没有找到生成的安装器：$installer" }
Write-Host "已生成 $installer"

$manifestScript = Join-Path $root "scripts\make-update-manifest.py"
& python $manifestScript --version $Version --artifacts $output
if ($LASTEXITCODE -ne 0) { throw "生成 update-manifest.json 失败" }
