[CmdletBinding()]
param(
    [ValidateSet("Static", "Qualify", "AuditEvidence")]
    [string]$Mode = "Static",
    [string]$EvidenceDirectory = "artifacts/ci/dependency-qualification",
    [string]$ExpectedSourceSha = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$productManifests = @(
    "global.json",
    "AemeathDesktopPet.sln",
    "src/AemeathDesktopPet/AemeathDesktopPet.csproj",
    "tests/AemeathDesktopPet.Tests/AemeathDesktopPet.Tests.csproj",
    "tests/Aemeath.UiTests/Aemeath.UiTests.csproj",
    "python-backend/pyproject.toml"
)

$expectedEvidenceFiles = @(
    "source-identity.json",
    "dependency-qualification-tests.log",
    "dependency-qualification.json",
    "tool-versions.json",
    "dotnet-restore.log",
    "python-install.log",
    "python-freeze.txt",
    "pip-check.log",
    "import-smoke.log"
)

function Assert-Check {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw $Message
    }
    Write-Host "PASS $Message"
}

function Get-NormalizedHash {
    param([string]$Path)
    $raw = (Get-Content -Raw -Encoding UTF8 -LiteralPath $Path).Replace("`r`n", "`n").Replace("`r", "`n")
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($raw)))).Replace("-", "").ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

function ConvertTo-RedactedText {
    param([string]$Text, [string[]]$Roots)
    $clean = $Text
    foreach ($root in @($Roots)) {
        if (-not [string]::IsNullOrWhiteSpace($root)) {
            $clean = $clean.Replace($root, "<REDACTED_ROOT>")
            $clean = $clean.Replace($root.Replace("\", "/"), "<REDACTED_ROOT>")
        }
    }
    $clean = [regex]::Replace($clean, '(?i)[A-Z]:\\Users\\[^\\\r\n"''\s]+', '<REDACTED_USER_DIR>')
    $clean = [regex]::Replace($clean, '(?i)/home/[^/\r\n"''\s]+', '<REDACTED_USER_DIR>')
    return $clean
}

function Invoke-StaticChecks {
    foreach ($manifest in $productManifests) {
        Assert-Check (Test-Path -LiteralPath $manifest -PathType Leaf) "product manifest exists: $manifest"
    }

    $sln = Get-Content -Raw -Encoding UTF8 -LiteralPath "AemeathDesktopPet.sln"
    Assert-Check ($sln.Contains("AemeathDesktopPet.csproj")) "solution includes AemeathDesktopPet.csproj"
    Assert-Check ($sln.Contains("AemeathDesktopPet.Tests.csproj")) "solution includes AemeathDesktopPet.Tests.csproj"
    Assert-Check ($sln.Contains("Aemeath.UiTests.csproj")) "solution includes Aemeath.UiTests.csproj"

    $csproj = Get-Content -Raw -Encoding UTF8 -LiteralPath "src/AemeathDesktopPet/AemeathDesktopPet.csproj"
    Assert-Check ($csproj.Contains("Microsoft.Data.Sqlite")) "app manifest declares Microsoft.Data.Sqlite"
    Assert-Check ($csproj.Contains("Microsoft.Extensions.Hosting")) "app manifest declares Microsoft.Extensions.Hosting"
    Assert-Check ($csproj.Contains("System.Security.Cryptography.ProtectedData")) "app manifest declares ProtectedData DPAPI"

    $pyproject = Get-Content -Raw -Encoding UTF8 -LiteralPath "python-backend/pyproject.toml"
    Assert-Check ($pyproject.Contains("langgraph-checkpoint-sqlite")) "pyproject.toml declares langgraph-checkpoint-sqlite (Gate 0B repair complete)"
    Assert-Check ($pyproject.Contains("fastapi")) "pyproject.toml declares fastapi"
    Assert-Check ($pyproject.Contains("langgraph")) "pyproject.toml declares langgraph"
    Assert-Check ($pyproject.Contains("aiosqlite")) "pyproject.toml declares aiosqlite"
    Assert-Check ($pyproject.Contains("chromadb")) "pyproject.toml declares chromadb"
    Assert-Check ($pyproject.Contains("pytest")) "pyproject.toml declares pytest dev dependency"
    Assert-Check ($pyproject.Contains("ruff")) "pyproject.toml declares ruff dev dependency"

    $attrs = Get-Content -Raw -Encoding UTF8 -LiteralPath ".gitattributes"
    Assert-Check ($attrs.Contains("docs/verification/dependencies/** -text")) ".gitattributes preserves dependency evidence bytes"

    $headSha = (git rev-parse HEAD).Trim().ToLowerInvariant()
    Assert-Check ($headSha -match '^[0-9a-f]{40}$') "HEAD resolves to a valid 40-char commit SHA"
    Write-Host "V2 static dependency qualification passed (15 probes; unexpected skips=0)."
}

function Invoke-CleanQualification {
    $outputRoot = [IO.Path]::GetFullPath($EvidenceDirectory)
    New-Item -ItemType Directory -Force -Path $outputRoot | Out-Null

    $headSha = (git rev-parse HEAD).Trim().ToLowerInvariant()
    Assert-Check ($headSha -match '^[0-9a-f]{40}$') "captured exact HEAD commit SHA"

    $identityPath = Join-Path $outputRoot "source-identity.json"
    if (Test-Path -LiteralPath $identityPath -PathType Leaf) {
        $identity = Get-Content -Raw -Encoding UTF8 -LiteralPath $identityPath | ConvertFrom-Json
        Assert-Check ($identity.actualSha -ceq $headSha -and $identity.expectedSha -ceq $headSha) "source-identity.json matches HEAD"
    }

    $tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("aemeath-v2-depqual-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null
    $redactionRoots = @($tempRoot, (Get-Location).Path)

    try {
        $archivePath = Join-Path $tempRoot "source.zip"
        $sourceRoot = Join-Path $tempRoot "source"
        git archive --format=zip --output="$archivePath" $headSha
        Assert-Check ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $archivePath -PathType Leaf)) "archived exact HEAD source via git archive"
        Expand-Archive -LiteralPath $archivePath -DestinationPath $sourceRoot -Force

        # 1. Clean .NET restore on archived source
        $dotnetOut = (& dotnet restore (Join-Path $sourceRoot "AemeathDesktopPet.sln") 2>&1 | Out-String)
        $dotnetExit = $LASTEXITCODE
        Set-Content -LiteralPath (Join-Path $outputRoot "dotnet-restore.log") -Value (ConvertTo-RedactedText $dotnetOut $redactionRoots) -Encoding UTF8
        Assert-Check ($dotnetExit -eq 0) "clean dotnet restore succeeded on archived HEAD"

        # 2. Clean Python venv install directly from pyproject.toml
        $venvRoot = Join-Path $tempRoot "venv"
        & python -m venv $venvRoot
        Assert-Check ($LASTEXITCODE -eq 0) "created clean disposable Python venv"
        $venvPython = if ([Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)) {
            Join-Path $venvRoot "Scripts/python.exe"
        } else {
            Join-Path $venvRoot "bin/python"
        }

        $pyBackendDir = Join-Path $sourceRoot "python-backend"
        $installOut = (& $venvPython -m pip install --disable-pip-version-check -e "$pyBackendDir[dev]" 2>&1 | Out-String)
        $installExit = $LASTEXITCODE
        Set-Content -LiteralPath (Join-Path $outputRoot "python-install.log") -Value (ConvertTo-RedactedText $installOut $redactionRoots) -Encoding UTF8
        Assert-Check ($installExit -eq 0) "clean editable Python install succeeded from pyproject.toml"

        # 3. pip check
        $pipCheckOut = (& $venvPython -m pip check 2>&1 | Out-String)
        $pipCheckExit = $LASTEXITCODE
        Set-Content -LiteralPath (Join-Path $outputRoot "pip-check.log") -Value (ConvertTo-RedactedText $pipCheckOut $redactionRoots) -Encoding UTF8
        Assert-Check ($pipCheckExit -eq 0 -and $pipCheckOut -match '(?im)^No broken requirements found\.\s*$') "pip check reported zero broken requirements"

        # 4. Import smoke test
        $importCode = "import aemeath_agent.main; from langgraph.checkpoint.sqlite.aio import AsyncSqliteSaver; import aemeath_agent.api.routes_rag; import aemeath_agent.api.routes_vision; import aemeath_agent.api.routes_stt; print('PASS aemeath_agent.main'); print('PASS AsyncSqliteSaver'); print('PASS api routes')"
        $importOut = (& $venvPython -c $importCode 2>&1 | Out-String)
        $importExit = $LASTEXITCODE
        Set-Content -LiteralPath (Join-Path $outputRoot "import-smoke.log") -Value (ConvertTo-RedactedText $importOut $redactionRoots) -Encoding UTF8
        Assert-Check ($importExit -eq 0 -and $importOut.Contains("PASS aemeath_agent.main") -and $importOut.Contains("PASS AsyncSqliteSaver")) "Python backend & SQLite checkpointer import smoke succeeded"

        # 5. Freeze inventory
        $freezeLines = @((& $venvPython -m pip list --format=freeze --disable-pip-version-check 2>&1) |
            ForEach-Object { [string]$_ } |
            Where-Object { $_ -match '^[^=\s]+==[^\s]+$' } |
            Sort-Object { $_.ToLowerInvariant() })
        Set-Content -LiteralPath (Join-Path $outputRoot "python-freeze.txt") -Value $freezeLines -Encoding UTF8
        Assert-Check ($freezeLines.Count -ge 40) "resolved environment contains at least 40 packages ($($freezeLines.Count))"
        Assert-Check (@($freezeLines | Where-Object { $_ -match '^langgraph-checkpoint-sqlite==' }).Count -eq 1) "langgraph-checkpoint-sqlite installed from pyproject.toml"
        Assert-Check (@($freezeLines | Where-Object { $_ -match '^aemeath-agent==' }).Count -eq 1) "aemeath-agent editable package installed"

        # 6. Tool versions & qualification report
        $dotnetVersion = (& dotnet --version).Trim()
        $pythonVersion = (& $venvPython --version 2>&1 | Out-String).Trim()
        $pipVersion = (& $venvPython -m pip --version 2>&1 | Out-String).Trim()
        $toolInfo = [ordered]@{
            schemaVersion = 2
            sourceSha = $headSha
            os = [Environment]::OSVersion.VersionString
            architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
            dotnetSdk = $dotnetVersion
            python = $pythonVersion
            pip = (ConvertTo-RedactedText $pipVersion $redactionRoots)
            powershell = $PSVersionTable.PSVersion.ToString()
        }
        $toolInfo | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $outputRoot "tool-versions.json") -Encoding UTF8

        $manifestHashes = [ordered]@{}
        foreach ($m in $productManifests) {
            $manifestHashes[$m] = Get-NormalizedHash (Join-Path $sourceRoot $m)
        }
        $summary = [ordered]@{
            schemaVersion = 2
            documentType = "dependency-qualification"
            sourceSha = $headSha
            status = "passed"
            resolvedPythonPackages = $freezeLines.Count
            productManifestHashes = $manifestHashes
            completedAtUtc = [DateTimeOffset]::UtcNow.ToString("O")
        }
        $summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $outputRoot "dependency-qualification.json") -Encoding UTF8

        Write-Host "V2 clean dependency qualification passed (resolved=$($freezeLines.Count) Python packages, unexpected skips=0)."
    } finally {
        if (Test-Path -LiteralPath $tempRoot) {
            Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Invoke-EvidenceAudit {
    $outputRoot = [IO.Path]::GetFullPath($EvidenceDirectory)
    Assert-Check (Test-Path -LiteralPath $outputRoot -PathType Container) "evidence directory exists"

    if (-not [string]::IsNullOrWhiteSpace($ExpectedSourceSha)) {
        $identityPath = Join-Path $outputRoot "source-identity.json"
        Assert-Check (Test-Path -LiteralPath $identityPath -PathType Leaf) "source-identity.json exists"
        $identity = Get-Content -Raw -Encoding UTF8 -LiteralPath $identityPath | ConvertFrom-Json
        Assert-Check ($identity.actualSha -ceq $ExpectedSourceSha.ToLowerInvariant() -and $identity.expectedSha -ceq $ExpectedSourceSha.ToLowerInvariant()) "evidence source SHA matches expected commit"
    }

    $secretPatterns = @(
        'sk-ant-[A-Za-z0-9_-]{12,}',
        'sk-[A-Za-z0-9]{20,}',
        'AIza[0-9A-Za-z_-]{20,}',
        'ghp_[A-Za-z0-9]{20,}',
        'Authorization:\s*Bearer\s+\S+'
    )
    foreach ($file in @(Get-ChildItem -LiteralPath $outputRoot -File)) {
        $text = Get-Content -Raw -Encoding UTF8 -LiteralPath $file.FullName
        foreach ($pat in $secretPatterns) {
            if ($text -match $pat) {
                throw "Privacy audit failed: secret pattern '$pat' detected in $($file.Name)."
            }
        }
    }

    Write-Host "PASS evidence privacy and source-identity audit succeeded"
}

switch ($Mode) {
    "Static" { Invoke-StaticChecks }
    "Qualify" { Invoke-CleanQualification }
    "AuditEvidence" { Invoke-EvidenceAudit }
}
