[CmdletBinding()]
param(
    [string]$Root = "",
    [switch]$Staged,
    [string]$CommitMsgFile,
    [switch]$SkipGit,
    [switch]$NoBuild,
    [string[]]$Only
)

$ErrorActionPreference = "Stop"
if (-not $Root) { $Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path }

$ExpectedAuthor = "expDARE"
$ExpectedEmail = "5340947+ExtraPotions@users.noreply.github.com"
$ExpectedIdentity = "$ExpectedAuthor <$ExpectedEmail>"

function Strip-CsComments([string]$Text) {
    $noBlock = [regex]::Replace($Text, '/\*[\s\S]*?\*/', '')
    return [regex]::Replace($noBlock, '//[^\r\n]*', '')
}

function Test-CommitMessageText([string]$Message) {
    $errors = New-Object System.Collections.Generic.List[string]
    if ([string]::IsNullOrWhiteSpace($Message)) {
        $errors.Add("Commit message is empty.")
        return $errors
    }

    $lines = $Message -split "`r?`n"
    foreach ($line in $lines) {
        if ($line -match '^\s*#') { continue }
        if ($line -match '(?i)^\s*Co-Authored-By\s*:') {
            $errors.Add("Forbidden co-author trailer: $line")
        }
        if ($line -match '(?i)^\s*Signed-off-by\s*:\s*(.+?)\s*$') {
            $signer = $Matches[1]
            if ($signer -ne $ExpectedIdentity) {
                $errors.Add("Forbidden third-party Signed-off-by trailer: $line")
            }
        }
        if ($line -match '(?i)(Generated\s+(by|with)\b|\bAssisted\s+by\b|\bAuthored\s+by\b.*bot\b)') {
            $errors.Add("Forbidden automated attribution line: $line")
        }
        if ($line -match '(?i)\b[\w.+-]+@users\.noreply\.github\.com\b') {
            foreach ($m in [regex]::Matches($line, '(?i)\b[\w.+-]+@users\.noreply\.github\.com\b')) {
                if ($m.Value -ne $ExpectedEmail) {
                    $errors.Add("Unexpected noreply identity in commit message: $($m.Value)")
                }
            }
        }
        if ($line -match '(?i)\bnoreply@(anthropic|openai|github|google|x)\.com\b') {
            $errors.Add("Forbidden automated email in commit message: $line")
        }
    }
    return $errors
}

if ($CommitMsgFile) {
    if (-not (Test-Path -LiteralPath $CommitMsgFile)) {
        Write-Error "Commit message file not found: $CommitMsgFile"
        exit 1
    }
    $msg = Get-Content -LiteralPath $CommitMsgFile -Raw
    $msgErrors = Test-CommitMessageText $msg
    if ($msgErrors.Count -gt 0) {
        foreach ($e in $msgErrors) { Write-Host "[FAIL] commit-msg: $e" -ForegroundColor Red }
        exit 1
    }
    Write-Host "[PASS] commit-msg" -ForegroundColor Green
    exit 0
}

$Root = (Resolve-Path -LiteralPath $Root).Path
$script:Failures = New-Object System.Collections.Generic.List[string]
$script:Passed = New-Object System.Collections.Generic.List[string]

function Run-Check([string]$Name, [scriptblock]$Body) {
    if ($Only -and ($Only -notcontains $Name)) { return }
    try {
        $errs = & $Body
        $errList = @()
        if ($null -ne $errs) {
            foreach ($item in @($errs)) {
                if (-not [string]::IsNullOrWhiteSpace([string]$item)) {
                    $errList += [string]$item
                }
            }
        }
        if ($errList.Count -gt 0) {
            foreach ($e in $errList) {
                $msg = "${Name}: $e"
                $script:Failures.Add($msg)
                Write-Host "[FAIL] $msg" -ForegroundColor Red
            }
        } else {
            $script:Passed.Add($Name)
            Write-Host "[PASS] $Name" -ForegroundColor Green
        }
    } catch {
        $msg = "${Name}: $($_.Exception.Message)"
        $script:Failures.Add($msg)
        Write-Host "[FAIL] $msg" -ForegroundColor Red
    }
}

function Get-RepoTrackedFiles {
    if ($SkipGit -or -not (Test-Path -LiteralPath (Join-Path $Root ".git"))) {
        return Get-ChildItem -LiteralPath $Root -Recurse -File -Force |
            Where-Object { $_.FullName -notmatch '[\\/](\.git|bin|obj|publish)[\\/]' } |
            ForEach-Object { $_.FullName.Substring($Root.Length + 1).Replace('\', '/') }
    }
    $files = New-Object System.Collections.Generic.HashSet[string] ([System.StringComparer]::OrdinalIgnoreCase)
    $tracked = & git -C $Root ls-files 2>$null
    if ($LASTEXITCODE -eq 0) {
        foreach ($f in @($tracked)) { if ($f) { [void]$files.Add($f.Replace('\', '/')) } }
    }
    if ($Staged) {
        $stagedList = & git -C $Root diff --cached --name-only --diff-filter=ACMR 2>$null
        if ($LASTEXITCODE -eq 0) {
            foreach ($f in @($stagedList)) { if ($f) { [void]$files.Add($f.Replace('\', '/')) } }
        }
    }
    return @($files)
}

# 1. Project identity, Native AOT metadata, and MIT license
Run-Check "identity-and-metadata" {
    $errs = @()
    $csprojPath = Join-Path $Root "JuiceBar.csproj"
    if (-not (Test-Path -LiteralPath $csprojPath)) { return @("Missing JuiceBar.csproj") }
    $csproj = Get-Content -LiteralPath $csprojPath -Raw
    if ($csproj -notmatch '<Authors>\s*expDARE\s*</Authors>') { $errs += "JuiceBar.csproj <Authors> must be expDARE" }
    if ($csproj -notmatch '<Company>\s*ExtraPotions\s*</Company>') { $errs += "JuiceBar.csproj <Company> must be ExtraPotions" }
    if ($csproj -notmatch '<PublishAot>\s*true\s*</PublishAot>') { $errs += "JuiceBar.csproj <PublishAot> must be true" }
    if ($csproj -notmatch '<DebugType>\s*none\s*</DebugType>') { $errs += "JuiceBar.csproj <DebugType> must be none" }
    if ($csproj -match '<UseWindowsForms>\s*true\s*</UseWindowsForms>') { $errs += "JuiceBar.csproj must not enable UseWindowsForms" }
    if ($csproj -match '<UseWPF>\s*true\s*</UseWPF>') { $errs += "JuiceBar.csproj must not enable UseWPF" }

    $licensePath = Join-Path $Root "LICENSE"
    if (-not (Test-Path -LiteralPath $licensePath)) { $errs += "Missing LICENSE" }
    else {
        $lic = Get-Content -LiteralPath $licensePath -Raw
        if ($lic -notmatch 'MIT License') { $errs += "LICENSE must be MIT License" }
        if ($lic -notmatch 'expDARE') { $errs += "LICENSE copyright must name expDARE" }
    }
    return $errs
}

# 2. Forbidden tracked or staged files
Run-Check "forbidden-files" {
    $errs = @()
    $patterns = @(
        '(?i)(^|/)(HANDOFF|RECEIPT)\.md$',
        '(?i)(^|/)(bin|obj|publish)/',
        '(?i)(^|/)\.env(\.|$)',
        '(?i)\.(pem|key|pfx|p12|snk)$',
        '(?i)(^|/)Recovery\.txt$',
        '(?i)(^|/).*(secret|credential|password|token)\.(txt|json|yml|yaml|env|ini|cfg)$'
    )
    $candidates = Get-RepoTrackedFiles
    foreach ($rel in $candidates) {
        foreach ($pat in $patterns) {
            if ($rel -match $pat) {
                $errs += "Forbidden tracked/staged file: $rel"
                break
            }
        }
    }
    return $errs
}

# 3. Local path leak and attribution hygiene across tracked text files
Run-Check "attribution-and-hygiene" {
    $errs = @()
    $textExt = @('.cs', '.csproj', '.manifest', '.md', '.yml', '.yaml', '.json', '.txt', '.ps1', '.sh', '.svg')
    $selfScripts = @('scripts/check.ps1', 'scripts/test-checks.ps1', '.githooks/pre-commit', '.githooks/commit-msg', '.githooks/pre-push')

    foreach ($rel in (Get-RepoTrackedFiles)) {
        $full = Join-Path $Root ($rel.Replace('/', '\'))
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
        $ext = [System.IO.Path]::GetExtension($rel).ToLowerInvariant()
        $isHook = $rel.StartsWith(".githooks/")
        if (-not ($isHook -or $rel -eq "LICENSE" -or $rel -eq ".gitignore" -or $rel -eq ".gitattributes" -or ($textExt -contains $ext))) {
            continue
        }
        $content = Get-Content -LiteralPath $full -Raw
        if ($null -eq $content) { continue }

        if ($selfScripts -notcontains $rel) {
            if ($content -match '(?i)[a-z]:\\Users\\') {
                $errs += "Local Windows user path found in $rel"
            }
            if ($content -match '(?i)/Users/[A-Za-z0-9._-]+/') {
                $errs += "Local macOS user path found in $rel"
            }
            if ($content -match '(?im)^\s*(Co-Authored-By\s*:|Generated\s+(by|with)\b)') {
                $errs += "Forbidden attribution line found in $rel"
            }
        } else {
            # Even in check scripts, never hardcode a concrete local username path.
            if ($content -match '(?i)[a-z]:\\Users\\[A-Za-z0-9._-]+\\') {
                $errs += "Concrete local user path found in $rel"
            }
        }
    }
    return $errs
}

# 4. Manifest least-privilege and source privacy / no-WinForms-WPF guarantees
Run-Check "manifest-and-privacy" {
    $errs = @()
    $manifestPath = Join-Path $Root "app.manifest"
    if (-not (Test-Path -LiteralPath $manifestPath)) { return @("Missing app.manifest") }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw
    if ($manifest -notmatch 'level="asInvoker"') { $errs += 'app.manifest must set level="asInvoker"' }
    if ($manifest -notmatch 'uiAccess="false"') { $errs += 'app.manifest must set uiAccess="false"' }
    if ($manifest -match 'requireAdministrator|highestAvailable') { $errs += "app.manifest must never request elevation" }

    $srcDir = Join-Path $Root "src"
    if (Test-Path -LiteralPath $srcDir) {
        foreach ($f in (Get-ChildItem -LiteralPath $srcDir -Filter "*.cs" -File)) {
            $code = Strip-CsComments (Get-Content -LiteralPath $f.FullName -Raw)
            if ($code -match '\bSystem\.Windows\.(Forms|Presentation|Controls)\b') {
                $errs += "$($f.Name) references forbidden WinForms/WPF namespace"
            }
            if ($code -match '\b(System\.Net\.(Http|Sockets|WebClient)|HttpClient|WebClient|TcpClient|UdpClient|WebRequest|SocketsHttpHandler)\b') {
                $errs += "$($f.Name) references forbidden network API (violates offline privacy guarantee)"
            }
            # Native networking is allowed only in the manual, user-triggered updater.
            if ($f.Name -ne "Updater.cs" -and $code -match '(?i)\b(winhttp|wininet|urlmon|ws2_32|InternetOpen\w*|URLDownloadToFile\w*|WSAStartup)\b') {
                $errs += "$($f.Name) uses native network API outside Updater.cs (violates offline privacy guarantee)"
            }
            # Only the About tab may start an update check (never timers, startup or polling).
            if ($f.Name -notin @("Updater.cs", "SettingsMenu.cs") -and $code -match '\bUpdater\b(?!\.(CleanUp|Repo|Format|CurrentText|Current)\b)') {
                $errs += "$($f.Name) starts an update check outside the About tab (updates are manual only)"
            }
        }
        $upd = Join-Path $srcDir "Updater.cs"
        if (Test-Path -LiteralPath $upd) {
            $code = Strip-CsComments (Get-Content -LiteralPath $upd -Raw)
            if ($code -match '\b(SetTimer|System\.Threading\.Timer|PeriodicTimer)\b') {
                $errs += "Updater.cs must not schedule checks (updates are manual only)"
            }
            if ($code -notmatch 'const string Repo = "ExtraPotions/Juice-Bar";') {
                $errs += "Updater.cs must target the ExtraPotions/Juice-Bar repository"
            }
            # Raw text: comment stripping would cut URLs at "//".
            foreach ($m in [regex]::Matches((Get-Content -LiteralPath $upd -Raw), '(?i)\b(https?|wss?|ftp)://[^"\s{]*')) {
                if ($m.Value -notmatch '^https://(api\.github\.com/repos/|github\.com/)$|^https://(api\.github\.com/repos/|github\.com/)ExtraPotions/Juice-Bar') {
                    $errs += "Updater.cs contacts a non-allowlisted URL: $($m.Value)"
                }
            }
        }
        $menu = Join-Path $srcDir "SettingsMenu.cs"
        if (Test-Path -LiteralPath $menu) {
            $code = Strip-CsComments (Get-Content -LiteralPath $menu -Raw)
            if ($code -match '\b(SetTimer|System\.Threading\.Timer|PeriodicTimer)\b') {
                $errs += "SettingsMenu.cs must not use timers (update checks are manual only)"
            }
        }
    }
    return $errs
}

# 5. UI rules: never use checkboxes in menus (use On/Off labels or radio dots)
Run-Check "ui-rules" {
    $errs = @()
    $srcDir = Join-Path $Root "src"
    if (Test-Path -LiteralPath $srcDir) {
        foreach ($f in (Get-ChildItem -LiteralPath $srcDir -Filter "*.cs" -File)) {
            $code = Strip-CsComments (Get-Content -LiteralPath $f.FullName -Raw)
            if ($code -match '\b(MF_CHECKED|CheckMenuItem)\b') {
                $errs += "$($f.Name) uses menu checkbox API (use On/Off labels or CheckMenuRadioItem)"
            }
        }
    }
    return $errs
}

# 6. Read-only HID safety invariants (Keychron, Fractal Scape, Sony, Logitech)
Run-Check "hid-safety" {
    $errs = @()

    # KeychronUsb.cs: never write output report 178 (0xB2, DFU channel) or raw WriteFile
    $keychronPath = Join-Path $Root "src\KeychronUsb.cs"
    if (Test-Path -LiteralPath $keychronPath) {
        $code = Strip-CsComments (Get-Content -LiteralPath $keychronPath -Raw)
        if ($code -match '\b(178|0x[Bb]2)\b') { $errs += "KeychronUsb.cs references forbidden report 178/0xB2 (DFU channel)" }
        if ($code -match '\bWriteFile\b|write\s*:\s*true') { $errs += "KeychronUsb.cs must not send raw HID output writes" }
        if ($code -notmatch 'ReportId\s*=\s*81\b' -or $code -notmatch 'CmdDeviceInfo\s*=\s*6\b') {
            $errs += "KeychronUsb.cs must keep read-only ReportId=81, CmdDeviceInfo=6"
        }
    } else { $errs += "Missing src/KeychronUsb.cs" }

    # FractalUsb.cs: allowlist read-only queries (11 21, F1 21, F1 05); block 0x15, 0xB5, 0xF2
    $fractalPath = Join-Path $Root "src\FractalUsb.cs"
    if (Test-Path -LiteralPath $fractalPath) {
        $code = Strip-CsComments (Get-Content -LiteralPath $fractalPath -Raw)
        if ($code -match '\b0x(15|[Bb]5|[Ff]2)\b') {
            $errs += "FractalUsb.cs references forbidden firmware/reset opcode (0x15/0xB5/0xF2)"
        }
        if ($code -notmatch 'DongleFactory\s*=\s*0x11\b' -or $code -notmatch 'HeadsetFactory\s*=\s*0x[Ff]1\b' -or
            $code -notmatch 'GetBtAddr\s*=\s*0x05\b' -or $code -notmatch 'GetState\s*=\s*0x21\b') {
            $errs += "FractalUsb.cs read-only command constants were altered"
        }
        $allowedPairs = @('DongleFactory,GetState', 'HeadsetFactory,GetState', 'HeadsetFactory,GetBtAddr')
        foreach ($m in [regex]::Matches($code, '(?<!\?\s)Query\s*\(([^)]*)\)')) {
            $argList = $m.Groups[1].Value
            if ($argList -match 'SafeFileHandle') { continue } # method declaration
            $parts = $argList -split ',' | ForEach-Object { $_.Trim() }
            if ($parts.Count -lt 4) { $errs += "FractalUsb.cs unexpected Query call: $($m.Value)"; continue }
            $pair = "$($parts[2]),$($parts[3])"
            if ($allowedPairs -notcontains $pair) {
                $errs += "FractalUsb.cs Query call outside read-only allowlist: $pair"
            }
        }
    } else { $errs += "Missing src/FractalUsb.cs" }

    # SonyHid.cs: passive read-only only
    $sonyPath = Join-Path $Root "src\SonyHid.cs"
    if (Test-Path -LiteralPath $sonyPath) {
        $code = Strip-CsComments (Get-Content -LiteralPath $sonyPath -Raw)
        if ($code -notmatch 'readOnly\s*:\s*true') { $errs += "SonyHid.cs must open HID handles with readOnly: true" }
        if ($code -match 'write\s*:\s*true|\bHidD_SetFeature\b|\bWriteFile\b') {
            $errs += "SonyHid.cs must remain passive read-only (no writes or SetFeature)"
        }
    } else { $errs += "Missing src/SonyHid.cs" }

    # LogitechHid.cs: allowlisted read-only HID++ 2.0 feature IDs only
    $logiPath = Join-Path $Root "src\LogitechHid.cs"
    if (Test-Path -LiteralPath $logiPath) {
        $code = Strip-CsComments (Get-Content -LiteralPath $logiPath -Raw)
        $allowedFeats = @('0000', '0005', '1000', '1001', '1004')
        $featMatches = [regex]::Matches($code, '\bFeat[A-Za-z0-9_]*\s*=\s*0x([0-9A-Fa-f]{4})\b')
        if ($featMatches.Count -eq 0) { $errs += "LogitechHid.cs missing expected Feat* constants" }
        foreach ($m in $featMatches) {
            $hex = $m.Groups[1].Value.ToUpperInvariant()
            if ($allowedFeats -notcontains $hex) {
                $errs += "LogitechHid.cs defines non-allowlisted HID++ feature 0x$hex"
            }
        }
    } else { $errs += "Missing src/LogitechHid.cs" }

    return $errs
}

# 7. GitHub Actions workflow hardening (SHA pinning, allowed actions, minimal permissions)
Run-Check "workflow-hardening" {
    $errs = @()
    $wfPath = Join-Path $Root ".github\workflows\build.yml"
    if (-not (Test-Path -LiteralPath $wfPath)) { return @("Missing .github/workflows/build.yml") }
    $wf = Get-Content -LiteralPath $wfPath -Raw
    if ($wf -notmatch '(?m)^\s*contents:\s*read\s*$') { $errs += "build.yml must set permissions: contents: read" }
    if ($wf -notmatch '(?m)^\s*persist-credentials:\s*false\s*$') { $errs += "build.yml checkout must set persist-credentials: false" }
    foreach ($m in [regex]::Matches($wf, '(?m)^\s*(?:-\s*)?uses:\s*([^\s#]+)')) {
        $ref = $m.Groups[1].Value.Trim('"', "'")
        if ($ref -notmatch '^actions/[A-Za-z0-9_.-]+@[0-9a-f]{40}$') {
            $errs += "Workflow action must be SHA-pinned and allowlisted: $ref"
        }
    }
    return $errs
}

# 8. Threading safety: never run DeviceReader.Read or TaskbarLocator.Locate synchronously on the UI thread
Run-Check "threading-safety" {
    $errs = @()
    $ctrlPath = Join-Path $Root "src\Controller.cs"
    if (-not (Test-Path -LiteralPath $ctrlPath)) { return @("Missing src/Controller.cs") }
    $code = Strip-CsComments (Get-Content -LiteralPath $ctrlPath -Raw)

    foreach ($m in [regex]::Matches($code, '(?m)^.*DeviceReader\.Read.*$')) {
        $line = $m.Value.Trim()
        if ($line -notmatch 'Task\.Run\s*\([^)]*DeviceReader\.Read') {
            $errs += "Controller.cs calls DeviceReader.Read outside Task.Run: $line"
        }
    }

    # Ensure TaskbarLocator.Locate only appears inside ScanAnchors()
    $scanIdx = $code.IndexOf("private void ScanAnchors()")
    if ($scanIdx -lt 0) {
        $errs += "Controller.cs missing background ScanAnchors() method"
    } else {
        $braceStart = $code.IndexOf('{', $scanIdx)
        $depth = 0
        $scanEnd = $code.Length
        for ($i = $braceStart; $i -lt $code.Length; $i++) {
            if ($code[$i] -eq '{') { $depth++ }
            elseif ($code[$i] -eq '}') {
                $depth--
                if ($depth -eq 0) { $scanEnd = $i + 1; break }
            }
        }
        $outside = $code.Substring(0, $scanIdx) + $code.Substring($scanEnd)
        if ($outside -match '\bTaskbarLocator\.Locate\b') {
            $errs += "Controller.cs calls TaskbarLocator.Locate outside ScanAnchors()"
        }
        if ($code -notmatch 'ScanAnchors\(\)') {
            $errs += "Controller.cs never invokes ScanAnchors()"
        }
    }

    # Power and session notifications can arrive during registration, and their handler
    # (UpdateIdleState) uses _anchorTimer, so the timer must exist first (v1.9.1 startup NRE).
    $timerIdx = $code.IndexOf("_anchorTimer = new")
    if ($timerIdx -lt 0) {
        $errs += "Controller.cs never creates _anchorTimer"
    } else {
        foreach ($reg in @("WTSRegisterSessionNotification", "RegisterPowerSettingNotification")) {
            $regIdx = $code.IndexOf("Native.$reg" + "(")
            if ($regIdx -ge 0 -and $regIdx -lt $timerIdx) {
                $errs += "Controller.cs calls $reg before creating _anchorTimer"
            }
        }
    }
    return $errs
}

# 9. Git config identity and HEAD commit provenance
if (-not $SkipGit) {
    Run-Check "git-identity-and-head" {
        $errs = @()
        if (-not (Test-Path -LiteralPath (Join-Path $Root ".git"))) {
            return @("Not a git repository: $Root")
        }
        if ($env:GITHUB_ACTIONS -ne "true") {
            $userName = (& git -C $Root config user.name 2>$null | Out-String).Trim()
            $userEmail = (& git -C $Root config user.email 2>$null | Out-String).Trim()
            if ($userName -ne $ExpectedAuthor) { $errs += "git user.name is '$userName' (expected '$ExpectedAuthor')" }
            if ($userEmail -ne $ExpectedEmail) { $errs += "git user.email is '$userEmail' (expected '$ExpectedEmail')" }
        }

        $localHooksPath = (& git -C $Root config --local --get core.hooksPath 2>$null | Out-String).Trim()
        if ($localHooksPath) {
            $errs += "repo-local core.hooksPath is set ('$localHooksPath'); leave it unset so global hooks dispatch .githooks/ and .git/hooks/"
        }

        $null = & git -C $Root rev-parse --verify HEAD 2>$null
        if ($LASTEXITCODE -eq 0) {
            $authorId = (& git -C $Root show -s --format='%an <%ae>' HEAD 2>$null | Out-String).Trim()
            $committerId = (& git -C $Root show -s --format='%cn <%ce>' HEAD 2>$null | Out-String).Trim()
            if ($authorId -ne $ExpectedIdentity) { $errs += "HEAD author is '$authorId' (expected '$ExpectedIdentity')" }
            if ($committerId -ne $ExpectedIdentity) { $errs += "HEAD committer is '$committerId' (expected '$ExpectedIdentity')" }
            $headMsg = (& git -C $Root show -s --format='%B' HEAD 2>$null | Out-String)
            foreach ($e in (Test-CommitMessageText $headMsg)) { $errs += "HEAD message: $e" }
        }
        return $errs
    }
}

# 10. Clean Release build and unit tests
if (-not $NoBuild) {
    Run-Check "build" {
        $csprojPath = Join-Path $Root "JuiceBar.csproj"
        $assetsPath = Join-Path $Root "obj\project.assets.json"
        $argsList = @("build", $csprojPath, "-c", "Release", "-nologo")
        if (Test-Path -LiteralPath $assetsPath) { $argsList += "--no-restore" }
        $out = & dotnet @argsList 2>&1
        if ($LASTEXITCODE -ne 0) {
            return @("dotnet build failed:`n" + (($out | Out-String).Trim()))
        }
        return @()
    }

    $testProj = Join-Path $Root "tests\JuiceBar.Tests\JuiceBar.Tests.csproj"
    if (Test-Path -LiteralPath $testProj) {
        Run-Check "unit-tests" {
            $out = & dotnet run --project $testProj -c Release -nologo 2>&1
            if ($LASTEXITCODE -ne 0) {
                return @("unit tests failed:`n" + (($out | Out-String).Trim()))
            }
            return @()
        }
    }
}

Write-Host ""
Write-Host ("Checks complete: {0} passed, {1} failed." -f $script:Passed.Count, $script:Failures.Count)
if ($script:Failures.Count -gt 0) { exit 1 }
exit 0
