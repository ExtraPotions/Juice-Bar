[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$CheckScript = Join-Path $RepoRoot "scripts\check.ps1"
$TempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("juicebar-check-tests-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
$ExpectedAuthor = "expDARE"
$ExpectedEmail = "5340947+ExtraPotions@users.noreply.github.com"

$script:PassCount = 0
$script:FailCount = 0

function Invoke-Git([string]$RepoDir, [string[]]$GitArgs) {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $out = & git -C $RepoDir @GitArgs 2>&1
        return @{ Code = $LASTEXITCODE; Output = ($out | Out-String).Trim() }
    } finally {
        $ErrorActionPreference = $prev
    }
}

function New-FixtureRepo([string]$Name) {
    $dir = Join-Path $TempRoot $Name
    New-Item -ItemType Directory -Path $dir -Force | Out-Null

    foreach ($item in @("JuiceBar.csproj", "LICENSE", "app.manifest", ".gitignore", ".gitattributes", "README.md")) {
        $src = Join-Path $RepoRoot $item
        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $dir $item) }
    }
    foreach ($sub in @("src", ".github", ".githooks", "scripts")) {
        $srcSub = Join-Path $RepoRoot $sub
        if (Test-Path -LiteralPath $srcSub) { Copy-Item -LiteralPath $srcSub -Destination (Join-Path $dir $sub) -Recurse }
    }

    $null = Invoke-Git $dir @("init", "-q", "-b", "main")
    $null = Invoke-Git $dir @("config", "core.autocrlf", "false")
    $null = Invoke-Git $dir @("config", "user.name", $ExpectedAuthor)
    $null = Invoke-Git $dir @("config", "user.email", $ExpectedEmail)
    $null = Invoke-Git $dir @("add", "-A")
    $null = Invoke-Git $dir @("commit", "-q", "--no-verify", "-m", "Base fixture commit")
    return $dir
}

function Invoke-Check([string]$FixtureDir, [string[]]$ExtraArgs) {
    $allArgs = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $CheckScript, "-Root", $FixtureDir, "-NoBuild") + $ExtraArgs
    $out = & powershell.exe @allArgs 2>&1
    return @{ Code = $LASTEXITCODE; Output = ($out | Out-String).Trim() }
}

function Assert-Case([string]$Label, [bool]$ExpectFail, [int]$ExitCode, [string]$Output, [string]$MatchPattern = "") {
    $flat = [regex]::Replace($Output, '\s+', ' ')
    $ok = if ($ExpectFail) { $ExitCode -ne 0 } else { $ExitCode -eq 0 }
    if ($ok -and $MatchPattern -and ($flat -notmatch $MatchPattern)) { $ok = $false }
    if ($ok) {
        $script:PassCount++
        $kind = if ($ExpectFail) { "REJECTED (expected)" } else { "ACCEPTED (expected)" }
        Write-Host "[OK]   $Label -> $kind" -ForegroundColor Green
    } else {
        $script:FailCount++
        Write-Host "[FAIL] $Label -> exit=$ExitCode`n$Output" -ForegroundColor Red
    }
}

try {
    New-Item -ItemType Directory -Path $TempRoot -Force | Out-Null

    # 1. identity-and-metadata
    $r = New-FixtureRepo "identity"
    $good = Invoke-Check $r @("-Only", "identity-and-metadata")
    Assert-Case "identity-and-metadata (pass)" $false $good.Code $good.Output
    $csproj = Join-Path $r "JuiceBar.csproj"
    [IO.File]::WriteAllText($csproj, ([IO.File]::ReadAllText($csproj) -replace '<Authors>expDARE</Authors>', '<Authors>Other</Authors>'))
    $bad = Invoke-Check $r @("-Only", "identity-and-metadata")
    Assert-Case "identity-and-metadata (fail: wrong Authors)" $true $bad.Code $bad.Output "Authors"

    # 2. forbidden-files
    $r = New-FixtureRepo "forbidden"
    $good = Invoke-Check $r @("-Only", "forbidden-files", "-Staged")
    Assert-Case "forbidden-files (pass)" $false $good.Code $good.Output
    Set-Content -LiteralPath (Join-Path $r "HANDOFF.md") -Value "local notes"
    & git -C $r add -f HANDOFF.md
    $bad = Invoke-Check $r @("-Only", "forbidden-files", "-Staged")
    Assert-Case "forbidden-files (fail: staged HANDOFF.md)" $true $bad.Code $bad.Output "HANDOFF\.md"

    # 3. attribution-and-hygiene
    $r = New-FixtureRepo "hygiene"
    $good = Invoke-Check $r @("-Only", "attribution-and-hygiene")
    Assert-Case "attribution-and-hygiene (pass)" $false $good.Code $good.Output
    Add-Content -LiteralPath (Join-Path $r "README.md") -Value ("`n" + "C:" + "\Us" + "ers\alice\local.txt")
    $bad = Invoke-Check $r @("-Only", "attribution-and-hygiene")
    Assert-Case "attribution-and-hygiene (fail: local user path)" $true $bad.Code $bad.Output "Local Windows user path"

    # 4. manifest-and-privacy
    $r = New-FixtureRepo "manifest-privacy"
    $good = Invoke-Check $r @("-Only", "manifest-and-privacy")
    Assert-Case "manifest-and-privacy (pass)" $false $good.Code $good.Output
    $man = Join-Path $r "app.manifest"
    [IO.File]::WriteAllText($man, ([IO.File]::ReadAllText($man) -replace 'asInvoker', 'requireAdministrator'))
    $bad1 = Invoke-Check $r @("-Only", "manifest-and-privacy")
    Assert-Case "manifest-and-privacy (fail: requireAdministrator)" $true $bad1.Code $bad1.Output "elevation"
    [IO.File]::WriteAllText($man, ([IO.File]::ReadAllText($man) -replace 'requireAdministrator', 'asInvoker'))
    Add-Content -LiteralPath (Join-Path $r "src\Program.cs") -Value "`n// code`nclass BadNet { System.Net.Http.HttpClient c = new(); }"
    $bad2 = Invoke-Check $r @("-Only", "manifest-and-privacy")
    Assert-Case "manifest-and-privacy (fail: HttpClient)" $true $bad2.Code $bad2.Output "network API"

    # 4b. manual-only updater rules
    $r = New-FixtureRepo "updater-rules"
    $good = Invoke-Check $r @("-Only", "manifest-and-privacy")
    Assert-Case "updater-rules (pass)" $false $good.Code $good.Output
    $prog = Join-Path $r "src\Program.cs"
    $progText = [IO.File]::ReadAllText($prog)
    Add-Content -LiteralPath $prog -Value "`nclass BadNative { [System.Runtime.InteropServices.DllImport(`"winhttp.dll`")] static extern System.IntPtr WinHttpOpen(); }"
    $bad = Invoke-Check $r @("-Only", "manifest-and-privacy")
    Assert-Case "updater-rules (fail: winhttp outside Updater.cs)" $true $bad.Code $bad.Output "native network API outside Updater"
    [IO.File]::WriteAllText($prog, $progText)
    $ctl = Join-Path $r "src\Controller.cs"
    $ctlText = [IO.File]::ReadAllText($ctl)
    Add-Content -LiteralPath $ctl -Value "`nclass BadAuto { void Go() { new Updater().Check(); } }"
    $bad = Invoke-Check $r @("-Only", "manifest-and-privacy")
    Assert-Case "updater-rules (fail: check started outside About tab)" $true $bad.Code $bad.Output "outside the About tab"
    [IO.File]::WriteAllText($ctl, $ctlText)
    $upd = Join-Path $r "src\Updater.cs"
    $updText = [IO.File]::ReadAllText($upd)
    Add-Content -LiteralPath $upd -Value "`nclass BadTimer { System.Threading.Timer t = null!; }"
    $bad = Invoke-Check $r @("-Only", "manifest-and-privacy")
    Assert-Case "updater-rules (fail: scheduled check)" $true $bad.Code $bad.Output "must not schedule"
    [IO.File]::WriteAllText($upd, $updText)
    Add-Content -LiteralPath $upd -Value "`nclass BadHost { const string U = `"https://example.com/x`"; }"
    $bad = Invoke-Check $r @("-Only", "manifest-and-privacy")
    Assert-Case "updater-rules (fail: non-allowlisted URL)" $true $bad.Code $bad.Output "non-allowlisted URL"
    [IO.File]::WriteAllText($upd, $updText)
    $mnu = Join-Path $r "src\SettingsMenu.cs"
    Add-Content -LiteralPath $mnu -Value "`nclass BadMenuTimer { System.Threading.Timer t = null!; }"
    $bad = Invoke-Check $r @("-Only", "manifest-and-privacy")
    Assert-Case "updater-rules (fail: timer in settings menu)" $true $bad.Code $bad.Output "must not use timers"

    # 5. ui-rules
    $r = New-FixtureRepo "ui-rules"
    $good = Invoke-Check $r @("-Only", "ui-rules")
    Assert-Case "ui-rules (pass)" $false $good.Code $good.Output
    Add-Content -LiteralPath (Join-Path $r "src\Controller.cs") -Value "`n// bad`nclass BadUi { const uint X = MF_CHECKED; }"
    $bad = Invoke-Check $r @("-Only", "ui-rules")
    Assert-Case "ui-rules (fail: MF_CHECKED)" $true $bad.Code $bad.Output "checkbox"

    # 6. hid-safety (Keychron, Fractal, Sony, Logitech)
    $r = New-FixtureRepo "hid-safety"
    $good = Invoke-Check $r @("-Only", "hid-safety")
    Assert-Case "hid-safety (pass)" $false $good.Code $good.Output

    $kc = Join-Path $r "src\KeychronUsb.cs"
    $kcOrig = [IO.File]::ReadAllText($kc)
    [IO.File]::WriteAllText($kc, ($kcOrig -replace 'ReportId = 81', 'ReportId = 178'))
    $badKc = Invoke-Check $r @("-Only", "hid-safety")
    Assert-Case "hid-safety (fail: Keychron report 178)" $true $badKc.Code $badKc.Output "178"
    [IO.File]::WriteAllText($kc, $kcOrig)

    $fr = Join-Path $r "src\FractalUsb.cs"
    $frOrig = [IO.File]::ReadAllText($fr)
    [IO.File]::WriteAllText($fr, ($frOrig -replace 'GetState = 0x21', 'GetState = 0xF2'))
    $badFr = Invoke-Check $r @("-Only", "hid-safety")
    Assert-Case "hid-safety (fail: Fractal 0xF2 reset)" $true $badFr.Code $badFr.Output "0x15/0xB5/0xF2"
    [IO.File]::WriteAllText($fr, $frOrig)

    $sn = Join-Path $r "src\SonyHid.cs"
    $snOrig = [IO.File]::ReadAllText($sn)
    [IO.File]::WriteAllText($sn, ($snOrig -replace 'write: false', 'write: true'))
    $badSn = Invoke-Check $r @("-Only", "hid-safety")
    Assert-Case "hid-safety (fail: Sony write: true)" $true $badSn.Code $badSn.Output "passive read-only"
    [IO.File]::WriteAllText($sn, $snOrig)

    $lg = Join-Path $r "src\LogitechHid.cs"
    $lgOrig = [IO.File]::ReadAllText($lg)
    [IO.File]::WriteAllText($lg, ($lgOrig -replace 'FeatUnifiedBattery = 0x1004', 'FeatDpiWrite = 0x2201'))
    $badLg = Invoke-Check $r @("-Only", "hid-safety")
    Assert-Case "hid-safety (fail: Logitech non-allowlisted feature)" $true $badLg.Code $badLg.Output "0x2201"
    [IO.File]::WriteAllText($lg, $lgOrig)

    # 7. workflow-hardening
    $r = New-FixtureRepo "workflow"
    $good = Invoke-Check $r @("-Only", "workflow-hardening")
    Assert-Case "workflow-hardening (pass)" $false $good.Code $good.Output
    $wf = Join-Path $r ".github\workflows\build.yml"
    [IO.File]::WriteAllText($wf, ([IO.File]::ReadAllText($wf) -replace 'actions/checkout@[0-9a-f]{40}', 'actions/checkout@v7'))
    $bad = Invoke-Check $r @("-Only", "workflow-hardening")
    Assert-Case "workflow-hardening (fail: unpinned tag)" $true $bad.Code $bad.Output "SHA-pinned"

    # 8. threading-safety
    $r = New-FixtureRepo "threading"
    $good = Invoke-Check $r @("-Only", "threading-safety")
    Assert-Case "threading-safety (pass)" $false $good.Code $good.Output
    $ct = Join-Path $r "src\Controller.cs"
    Add-Content -LiteralPath $ct -Value "`nclass BadThread { void F() { DeviceReader.Read(); } }"
    $bad = Invoke-Check $r @("-Only", "threading-safety")
    Assert-Case "threading-safety (fail: sync DeviceReader.Read)" $true $bad.Code $bad.Output "Task\.Run"

    $r = New-FixtureRepo "threading-order"
    $ct = Join-Path $r "src\Controller.cs"
    $src = Get-Content -LiteralPath $ct -Raw
    $timerLine = [regex]::Match($src, '(?m)^[ \t]*_anchorTimer = new[^\r\n]*\r?\n').Value
    $powerLine = [regex]::Match($src, '(?m)^[ \t]*_powerNotify = Native\.RegisterPowerSettingNotification[^\r\n]*\r?\n').Value
    $swapped = $src.Replace($timerLine, "").Replace($powerLine, $powerLine + $timerLine)
    [System.IO.File]::WriteAllText($ct, $swapped)
    $bad = Invoke-Check $r @("-Only", "threading-safety")
    Assert-Case "threading-safety (fail: timer created after registrations)" $true $bad.Code $bad.Output "before creating _anchorTimer"

    # 8b. git-identity-and-head (including forbidding repo-local core.hooksPath)
    $r = New-FixtureRepo "git-head"
    $good = Invoke-Check $r @("-Only", "git-identity-and-head")
    Assert-Case "git-identity-and-head (pass)" $false $good.Code $good.Output
    $null = Invoke-Git $r @("config", "core.hooksPath", ".githooks")
    $badHooks = Invoke-Check $r @("-Only", "git-identity-and-head")
    Assert-Case "git-identity-and-head (fail: repo-local core.hooksPath)" $true $badHooks.Code $badHooks.Output "core\.hooksPath"
    $null = Invoke-Git $r @("config", "--unset", "core.hooksPath")
    $null = Invoke-Git $r @("config", "user.name", "Wrong Name")
    $bad = Invoke-Check $r @("-Only", "git-identity-and-head")
    Assert-Case "git-identity-and-head (fail: wrong user.name)" $true $bad.Code $bad.Output "git user\.name"

    # 9. pre-commit hook (invoked via -c core.hooksPath=.githooks without persisting local core.hooksPath)
    $r = New-FixtureRepo "hook-precommit"
    Set-Content -LiteralPath (Join-Path $r "README.md") -Value "updated"
    $null = Invoke-Git $r @("add", "README.md")

    $oldAuthor = $env:GIT_AUTHOR_NAME
    try {
        $env:GIT_AUTHOR_NAME = "Wrong Author"
        $res = Invoke-Git $r @("-c", "core.hooksPath=.githooks", "commit", "-m", "Valid message")
        Assert-Case "hook pre-commit (fail: wrong author)" $true $res.Code $res.Output "author must be"
    } finally {
        $env:GIT_AUTHOR_NAME = $oldAuthor
    }

    Set-Content -LiteralPath (Join-Path $r "HANDOFF.md") -Value "secret note"
    $null = Invoke-Git $r @("add", "-f", "HANDOFF.md")
    $res = Invoke-Git $r @("-c", "core.hooksPath=.githooks", "commit", "-m", "Valid message")
    Assert-Case "hook pre-commit (fail: staged HANDOFF.md)" $true $res.Code $res.Output "HANDOFF\.md"
    $null = Invoke-Git $r @("reset", "-q", "HANDOFF.md")
    Remove-Item -LiteralPath (Join-Path $r "HANDOFF.md") -Force

    # 10. commit-msg hook (Co-Authored-By failure + valid commit pass)
    $res = Invoke-Git $r @("-c", "core.hooksPath=.githooks", "commit", "-m", "Test commit", "-m", "Co-Authored-By: Bot <bot@example.com>")
    Assert-Case "hook commit-msg (fail: Co-Authored-By)" $true $res.Code $res.Output "co-author"

    $res = Invoke-Git $r @("-c", "core.hooksPath=.githooks", "commit", "-m", "Clean update to README")
    Assert-Case "hook pre-commit + commit-msg (pass)" $false $res.Code $res.Output

    # 11. pre-push hook (non-branch ref, bad author commit, bad commit message, valid branch push)
    $bare = Join-Path $TempRoot "remote.git"
    $null = & git init --bare -q $bare 2>&1
    $r = New-FixtureRepo "hook-prepush"
    $null = Invoke-Git $r @("remote", "add", "origin", $bare)

    $res = Invoke-Git $r @("-c", "core.hooksPath=.githooks", "push", "origin", "HEAD:refs/t3/probe")
    Assert-Case "hook pre-push (fail: refs/t3/*)" $true $res.Code $res.Output "refusing remote ref"

    $res = Invoke-Git $r @("-c", "core.hooksPath=.githooks", "push", "origin", "main")
    Assert-Case "hook pre-push (pass: valid main push)" $false $res.Code $res.Output

    # Create a bad-author commit bypassing pre-commit to prove pre-push catches it
    Add-Content -LiteralPath (Join-Path $r "README.md") -Value "`nmore"
    $null = Invoke-Git $r @("add", "README.md")
    $oldAn = $env:GIT_AUTHOR_NAME; $oldAe = $env:GIT_AUTHOR_EMAIL
    try {
        $env:GIT_AUTHOR_NAME = "Third Party"
        $env:GIT_AUTHOR_EMAIL = "third@example.com"
        $null = Invoke-Git $r @("commit", "-q", "--no-verify", "-m", "Unauthorized author commit")
    } finally {
        $env:GIT_AUTHOR_NAME = $oldAn; $env:GIT_AUTHOR_EMAIL = $oldAe
    }
    $res = Invoke-Git $r @("-c", "core.hooksPath=.githooks", "push", "origin", "main")
    Assert-Case "hook pre-push (fail: wrong author commit in range)" $true $res.Code $res.Output "has identity"

    # Reset to clean remote HEAD and test pre-push catching a Co-Authored-By commit message
    $null = Invoke-Git $r @("reset", "-q", "--hard", "HEAD~1")
    Add-Content -LiteralPath (Join-Path $r "README.md") -Value "`nmore2"
    $null = Invoke-Git $r @("add", "README.md")
    $null = Invoke-Git $r @("commit", "-q", "--no-verify", "-m", "Feature", "-m", "Co-Authored-By: Someone <someone@example.com>")
    $res = Invoke-Git $r @("-c", "core.hooksPath=.githooks", "push", "origin", "main")
    Assert-Case "hook pre-push (fail: Co-Authored-By in pushed commit)" $true $res.Code $res.Output "commit message policy"

    Write-Host ""
    Write-Host ("Self-tests complete: {0} passed, {1} failed." -f $script:PassCount, $script:FailCount)
    if ($script:FailCount -gt 0) { exit 1 }
    exit 0
} finally {
    if (Test-Path -LiteralPath $TempRoot) {
        Remove-Item -LiteralPath $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
