
$Root = Get-Location

$ExportFolder = Join-Path $Root "CodeExports"
New-Item -ItemType Directory -Force -Path $ExportFolder | Out-Null

$ExportFile = Join-Path $ExportFolder "all_code_without_test.txt"

# Reset export file
Set-Content -Path $ExportFile -Value "" -Encoding UTF8

# Find all non-test projects
$Projects = Get-ChildItem -Path $Root -Recurse -Filter *.csproj |
    Where-Object {
        $_.BaseName -notmatch '(?i)(test|tests)'
    }

foreach ($Project in $Projects) {

    $ProjectDir  = $Project.Directory.FullName
    $ProjectName = $Project.BaseName

    Write-Host "Processing: $ProjectName" -ForegroundColor Cyan

    $Files = Get-ChildItem -Path $ProjectDir -Recurse -File -Filter *.cs |
        Where-Object {
            $_.FullName -notmatch '[\\/](bin|obj|\.vs|node_modules|\.git)[\\/]' -and
            $_.FullName -notmatch '[\\/]Migrations[\\/]'
        }

    foreach ($File in $Files) {

        Write-Host "  Exporting: $($File.Name)" -ForegroundColor Yellow

        $Header = @"

==================================================
PROJECT: $ProjectName
FILE: $($File.FullName)
==================================================

"@

        Add-Content -Path $ExportFile -Value $Header -Encoding UTF8
        Get-Content -Path $File.FullName -Raw |
            Add-Content -Path $ExportFile -Encoding UTF8
        Add-Content -Path $ExportFile -Value "`r`n" -Encoding UTF8
    }
}

Write-Host ""
Write-Host "DONE. Export saved to: $ExportFile" -ForegroundColor Green
