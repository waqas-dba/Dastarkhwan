
$Root = Get-Location

$ExportFolder = Join-Path $Root "CodeExports"

# Create export folder
New-Item -ItemType Directory -Force -Path $ExportFolder | Out-Null

# Find projects, excluding test projects
$Projects = Get-ChildItem -Path $Root -Recurse -Filter *.csproj |
    Where-Object {
        $_.BaseName -notmatch '(?i)(^|[._-])(test|tests|unittests|integrationtests)([._-]|$)'
    }

foreach ($Project in $Projects) {

    $ProjectDir  = $Project.Directory.FullName
    $ProjectName = $Project.BaseName

    $ProjectFile = Join-Path $ExportFolder "$ProjectName.txt"

    # Reset file
    Set-Content -Path $ProjectFile -Value "" -Encoding UTF8

    Write-Host ""
    Write-Host "Processing Project: $ProjectName" -ForegroundColor Cyan

    $Files = Get-ChildItem -Path $ProjectDir -Recurse -File -Filter *.cs |
        Where-Object {

            $_.FullName -notmatch '[\\/](bin|obj|\.vs|node_modules|\.git|Migrations)[\\/]' -and
            $_.FullName -notmatch '(?i)[\\/][^\\/]*(test|tests|unittests|integrationtests)[^\\/]*[\\/]'

        }

    foreach ($File in $Files) {

        Write-Host "  Exporting: $($File.Name)" -ForegroundColor Yellow

        $Header = @"

==================================================
FILE: $($File.FullName)
==================================================

"@

        $Content = Get-Content -Path $File.FullName -Raw

        Add-Content -Path $ProjectFile -Value $Header -Encoding UTF8
        Add-Content -Path $ProjectFile -Value $Content -Encoding UTF8
        Add-Content -Path $ProjectFile -Value "`r`n" -Encoding UTF8
    }

    Write-Host "Saved: $ProjectFile" -ForegroundColor Green
}

Write-Host ""
Write-Host "DONE. Non-test project exports created." -ForegroundColor Magenta
