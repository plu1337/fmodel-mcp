param()
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$testRoot = Join-Path $repoRoot ('artifacts/installer-test-' + [Guid]::NewGuid().ToString('N'))
$package = Join-Path $repoRoot 'artifacts/fmodel-mcp'
$installer = Join-Path $package 'Install-Mcp.ps1'
New-Item -ItemType Directory -Path $testRoot | Out-Null
try {
    $utf8NoBom = [Text.UTF8Encoding]::new($false)
    function Read-Utf8Json([string]$Path) {
        return ([IO.File]::ReadAllText($Path, $utf8NoBom) | ConvertFrom-Json)
    }
    function Invoke-InstallerCapture([string[]]$Arguments) {
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $out = (& powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer @Arguments 2>&1 | Out-String)
            return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $out }
        } finally {
            $ErrorActionPreference = $prevEap
        }
    }
    function Invoke-Pwsh7InstallerCapture([string[]]$Arguments) {
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $out = (& pwsh -NoProfile -File $installer @Arguments 2>&1 | Out-String)
            return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $out }
        } finally {
            $ErrorActionPreference = $prevEap
        }
    }

    # Include non-ASCII (CJK) directory and game names to validate explicit UTF-8 handling on Windows PowerShell 5.1.
    $gameRoot = Join-Path $testRoot '测试游戏-fake-game'
    New-Item -ItemType Directory -Path $gameRoot | Out-Null
    $mappingRoot = Join-Path $testRoot '.data/mappings'
    New-Item -ItemType Directory -Path $mappingRoot -Force | Out-Null
    $savedSettings = Join-Path $testRoot 'FModelSettings.json'
    $fixtureKey = 'AB' * 32
    $settingsJson = @{ GameDirectory = $gameRoot; OutputDirectory = $testRoot; PerDirectory = @{ $gameRoot = @{
        GameName = '测试游戏Fixture'; GameDirectory = $gameRoot; UeVersion = 'GAME_UE5_8'; TexturePlatform = 0;
        AesKeys = @{ mainKey = $fixtureKey }; Endpoints = @(@{}, @{})
    } } } | ConvertTo-Json -Depth 10
    [IO.File]::WriteAllText($savedSettings, $settingsJson, $utf8NoBom)

    # 1. Default fresh install (without -TrustSavedGameRoots) preserves static inputRoots and trustSavedGameRoots=false.
    $staticInstallRoot = Join-Path $testRoot 'static-install'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -PackagePath $package -InstallRoot $staticInstallRoot -FModelSettingsPath $savedSettings -SkipRegistration
    if ($LASTEXITCODE -ne 0) { throw 'Default static fresh installation failed.' }
    $staticConfigPath = Join-Path $staticInstallRoot 'config.json'
    $staticConfig = Read-Utf8Json $staticConfigPath
    if ($staticConfig.trustSavedGameRoots -ne $false) { throw 'Default fresh installation must keep trustSavedGameRoots=false.' }
    if ($staticConfig.fmodelSettingsPath -ne $savedSettings) { throw 'Default fresh installation did not record fmodelSettingsPath.' }
    if ($gameRoot -notin $staticConfig.inputRoots -or $mappingRoot -notin $staticConfig.inputRoots) { throw 'Default static installation did not import selected game and mapping roots.' }
    if (([IO.File]::ReadAllText($staticConfigPath, $utf8NoBom)).Contains($fixtureKey)) { throw 'Static installer copied an AES key into MCP configuration.' }

    # 2. Opt-in -TrustSavedGameRoots fresh install enables dynamic trust without baking saved dirs into static inputRoots.
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -InstallRoot $testRoot -FModelSettingsPath $savedSettings -TrustSavedGameRoots -SkipRegistration
    if ($LASTEXITCODE -ne 0) { throw 'Opt-in dynamic fresh installation failed.' }
    $configPath = Join-Path $testRoot 'config.json'
    $config = Read-Utf8Json $configPath
    if (!(Test-Path -LiteralPath $config.inputRoots[0] -PathType Container)) { throw 'Default input folder was not created.' }
    if ($config.fmodelSettingsPath -ne $savedSettings -or $config.trustSavedGameRoots -ne $true) { throw 'Opt-in dynamic saved FModel trust was not enabled.' }
    if ($gameRoot -in $config.inputRoots -or $mappingRoot -in $config.inputRoots) { throw 'Opt-in dynamic install should not bake saved game/mapping roots into static inputRoots.' }
    if (([IO.File]::ReadAllText($configPath, $utf8NoBom)).Contains($fixtureKey)) { throw 'Dynamic installer copied an AES key into MCP configuration.' }

    # 3. Corrupted AppSettings.json under Windows PowerShell 5.1 must NOT echo secret contents in EITHER static mode ($staticInstallRoot) OR dynamic mode ($testRoot).
    $corruptSettings = Join-Path $testRoot 'CorruptFModelSettings.json'
    $secretSentinel = 'TOPSECRET_KEY_SENTINEL_0123456789ABCDEF'
    [IO.File]::WriteAllText($corruptSettings, "{ `"AesKeys`": { `"mainKey`": `"$secretSentinel`" ", $utf8NoBom)

    $beforeStaticCorrupt = [IO.File]::ReadAllBytes($staticConfigPath)
    $staticCorruptRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $staticInstallRoot, '-FModelSettingsPath', $corruptSettings, '-SkipRegistration')
    if ($staticCorruptRes.ExitCode -eq 0) { throw 'Corrupt AppSettings.json should have failed static installation.' }
    if ($staticCorruptRes.Output.Contains($secretSentinel)) { throw 'Static installer echoed raw corrupted AppSettings.json secret under Windows PowerShell 5.1.' }
    if ([Convert]::ToBase64String($beforeStaticCorrupt) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($staticConfigPath))) { throw 'Failed static corrupt-JSON run mutated config.json.' }

    $beforeDynCorrupt = [IO.File]::ReadAllBytes($configPath)
    $dynCorruptRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-FModelSettingsPath', $corruptSettings, '-TrustSavedGameRoots', '-SkipRegistration')
    if ($dynCorruptRes.ExitCode -eq 0) { throw 'Corrupt AppSettings.json should have failed dynamic installation.' }
    if ($dynCorruptRes.Output.Contains($secretSentinel)) { throw 'Dynamic installer echoed raw corrupted AppSettings.json secret under Windows PowerShell 5.1.' }
    if ([Convert]::ToBase64String($beforeDynCorrupt) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($configPath))) { throw 'Failed dynamic corrupt-JSON run mutated config.json.' }

    # 4. Update installation preserves existing config.json byte-for-byte (both static false and dynamic true).
    $config.maxSessions = 2
    [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 10), $utf8NoBom)
    $before = [IO.File]::ReadAllBytes($configPath)
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -PackagePath $package -InstallRoot $testRoot -SkipRegistration
    if ($LASTEXITCODE -ne 0) { throw 'Dynamic update installation failed.' }
    if ([Convert]::ToBase64String($before) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($configPath))) { throw 'Update changed existing dynamic settings.' }
    $client = Read-Utf8Json (Join-Path $testRoot 'mcp-client.json')
    if (!(Test-Path -LiteralPath $client.mcpServers.fmodel.command)) { throw 'Generated MCP client configuration has no executable.' }
    if ((Get-ChildItem -LiteralPath (Join-Path $testRoot 'versions') -Directory).Count -ne 2) { throw 'Update did not use a separate version directory.' }

    $beforeStaticUpdate = [IO.File]::ReadAllBytes($staticConfigPath)
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -PackagePath $package -InstallRoot $staticInstallRoot -SkipRegistration
    if ($LASTEXITCODE -ne 0) { throw 'Static update installation failed.' }
    if ([Convert]::ToBase64String($beforeStaticUpdate) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($staticConfigPath))) { throw 'Static update changed existing static config.json.' }
    if ((Read-Utf8Json $staticConfigPath).trustSavedGameRoots -ne $false) { throw 'Static update flipped trustSavedGameRoots from false to true.' }

    # 5. Strict JSON boolean check matching ServerOptions.cs: string "false" and JSON null MUST be rejected; case-insensitive "TrustSavedGameRoots": true MUST be recognized.
    $stringBoolRoot = Join-Path $testRoot 'string-bool-install'
    New-Item -ItemType Directory -Path $stringBoolRoot -Force | Out-Null
    $stringBoolCfg = Join-Path $stringBoolRoot 'config.json'
    [IO.File]::WriteAllText($stringBoolCfg, (@{
        inputRoots = @($gameRoot)
        outputRoot = (Join-Path $stringBoolRoot 'Exports')
        oodleLibrary = $null
        fmodelSettingsPath = $savedSettings
        trustSavedGameRoots = 'false'
        maxSessions = 4; maxJobs = 32; maxBatchAssets = 500; maxReadBytes = 268435456; maxResponseChars = 100000
    } | ConvertTo-Json -Depth 10), $utf8NoBom)
    $beforeStrBool = [IO.File]::ReadAllBytes($stringBoolCfg)
    $strBoolRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $stringBoolRoot, '-SkipRegistration')
    if ($strBoolRes.ExitCode -eq 0) { throw "Expected string 'false' for trustSavedGameRoots to fail, got: $($strBoolRes.Output)" }
    if ([Convert]::ToBase64String($beforeStrBool) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($stringBoolCfg))) { throw 'Failed string-boolean check mutated config.json.' }

    [IO.File]::WriteAllText($stringBoolCfg, (@{
        inputRoots = @($gameRoot)
        outputRoot = (Join-Path $stringBoolRoot 'Exports')
        oodleLibrary = $null
        fmodelSettingsPath = $savedSettings
        trustSavedGameRoots = $null
        maxSessions = 4; maxJobs = 32; maxBatchAssets = 500; maxReadBytes = 268435456; maxResponseChars = 100000
    } | ConvertTo-Json -Depth 10), $utf8NoBom)
    $beforeNullBool = [IO.File]::ReadAllBytes($stringBoolCfg)
    $nullBoolRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $stringBoolRoot, '-SkipRegistration')
    if ($nullBoolRes.ExitCode -eq 0) { throw "Expected explicit JSON null for trustSavedGameRoots to fail, got: $($nullBoolRes.Output)" }
    if ([Convert]::ToBase64String($beforeNullBool) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($stringBoolCfg))) { throw 'Failed null-boolean check mutated config.json.' }

    $caseBoolRoot = Join-Path $testRoot 'case-bool-install'
    New-Item -ItemType Directory -Path $caseBoolRoot -Force | Out-Null
    $caseBoolCfg = Join-Path $caseBoolRoot 'config.json'
    [IO.File]::WriteAllText($caseBoolCfg, (@{
        InputRoots = @($gameRoot)
        OutputRoot = (Join-Path $caseBoolRoot 'Exports')
        OodleLibrary = $null
        FModelSettingsPath = $savedSettings
        TrustSavedGameRoots = $true
        MaxSessions = 4; MaxJobs = 32; MaxBatchAssets = 500; MaxReadBytes = 268435456; MaxResponseChars = 100000
    } | ConvertTo-Json -Depth 10), $utf8NoBom)
    $caseBoolRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $caseBoolRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
    if ($caseBoolRes.ExitCode -ne 0) { throw "Expected PascalCase 'TrustSavedGameRoots': true to be recognized on migration, got: $($caseBoolRes.Output)" }
    $afterCaseBool = Read-Utf8Json $caseBoolCfg
    if ($afterCaseBool.trustSavedGameRoots -ne $true) { throw 'PascalCase TrustSavedGameRoots migration did not preserve trustSavedGameRoots=true.' }
    if ($gameRoot -in @($afterCaseBool.inputRoots)) { throw 'PascalCase TrustSavedGameRoots migration did not prune migrated gameRoot.' }

    # 5b. Duplicate JSON properties and JSON comments in config.json (including comment-with-brace bypass attempts on PS 7) MUST be rejected on BOTH PS 5.1 and PS 7 without rewriting config.json.
    $dupCfgRoot = Join-Path $testRoot 'dup-prop-install'
    New-Item -ItemType Directory -Path $dupCfgRoot -Force | Out-Null
    $dupCfgPath = Join-Path $dupCfgRoot 'config.json'
    $dupAltOut = Join-Path $dupCfgRoot 'ExportsAlt'
    $escGame = $gameRoot.Replace('\', '\\')
    $escDupOut = (Join-Path $dupCfgRoot 'Exports').Replace('\', '\\')
    $escSaved = $savedSettings.Replace('\', '\\')
    $dupExactJson = "{`"inputRoots`":[`"$escGame`"],`"outputRoot`":`"$escDupOut`",`"fmodelSettingsPath`":`"$escSaved`",`"trustSavedGameRoots`":true,`"trustSavedGameRoots`":false}"
    $dupCaseJson = "{`"inputRoots`":[`"$escGame`"],`"outputRoot`":`"$escDupOut`",`"fmodelSettingsPath`":`"$escSaved`",`"trustSavedGameRoots`":false,`"TrustSavedGameRoots`":true}"
    $commentBypassJson = "{`n// {`n`"inputRoots`":[`"$escGame`"],`"outputRoot`":`"$escDupOut`",`"fmodelSettingsPath`":`"$escSaved`",`"trustSavedGameRoots`":false,`"trustSavedGameRoots`":true}"
    $blockCommentBypassJson = "{/* { */ `"inputRoots`":[`"$escGame`"],`"outputRoot`":`"$escDupOut`",`"fmodelSettingsPath`":`"$escSaved`",`"trustSavedGameRoots`":false,`"trustSavedGameRoots`":true}"
    $unquotedKeyDupJson = "{`"inputRoots`":[`"$escGame`"],`"outputRoot`":`"$escDupOut`",`"fmodelSettingsPath`":`"$escSaved`",trustSavedGameRoots:false,trustSavedGameRoots:true}"
    $singleQuotedKeyDupJson = "{`"inputRoots`":[`"$escGame`"],`"outputRoot`":`"$escDupOut`",`"fmodelSettingsPath`":`"$escSaved`",'trustSavedGameRoots':false,'trustSavedGameRoots':true}"
    $trailingCommaJson = "{`"inputRoots`":[`"$escGame`",],`"outputRoot`":`"$escDupOut`",`"fmodelSettingsPath`":`"$escSaved`",`"trustSavedGameRoots`":false}"
    $softHyphenKeyJson = "{`"inputRoots`":[`"$escGame`"],`"outputRoot`":`"$escDupOut`",`"fmodelSettingsPath`":`"$escSaved`",`"Trust\u00adSavedGameRoots`":true}"
    foreach ($dupCase in @(
        @{ Name = 'exact'; Json = $dupExactJson; Args = @('-OutputRoot', $dupAltOut) },
        @{ Name = 'case-variant'; Json = $dupCaseJson; Args = @('-OutputRoot', $dupAltOut) },
        @{ Name = 'line-comment-dup'; Json = $commentBypassJson; Args = @('-OutputRoot', $dupAltOut) },
        @{ Name = 'block-comment-dup'; Json = $blockCommentBypassJson; Args = @('-OutputRoot', $dupAltOut) },
        @{ Name = 'unquoted-key-dup'; Json = $unquotedKeyDupJson; Args = @('-OutputRoot', $dupAltOut) },
        @{ Name = 'single-quoted-key-dup'; Json = $singleQuotedKeyDupJson; Args = @('-OutputRoot', $dupAltOut) },
        @{ Name = 'trailing-comma'; Json = $trailingCommaJson; Args = @('-OutputRoot', $dupAltOut) },
        @{ Name = 'soft-hyphen-key'; Json = $softHyphenKeyJson; Args = @('-ImportFModel') }
    )) {
        [IO.File]::WriteAllText($dupCfgPath, $dupCase.Json, $utf8NoBom)
        $beforeDup = [IO.File]::ReadAllBytes($dupCfgPath)
        foreach ($hostName in @('PS 5.1', 'PS 7')) {
            # Pass -OutputRoot / -ImportFModel so a missed rejection would rewrite config.json into a clean single-key file before smoke runs.
            $callArgs = @('-PackagePath', $package, '-InstallRoot', $dupCfgRoot) + @($dupCase.Args) + @('-SkipRegistration')
            $res = if ($hostName -eq 'PS 5.1') {
                Invoke-InstallerCapture $callArgs
            } else {
                Invoke-Pwsh7InstallerCapture $callArgs
            }
            if ($res.ExitCode -eq 0) { throw "Expected $($dupCase.Name) config.json to fail on ${hostName}, got: $($res.Output)" }
            if ([Convert]::ToBase64String($beforeDup) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($dupCfgPath))) {
                throw "Failed $($dupCase.Name) config.json check on $hostName mutated config.json."
            }
        }
    }

    # 6. >16 -AdditionalFModelSettingsPaths MUST fail upfront BEFORE touching disk.
    $seventeenPaths = @(1..17 | ForEach-Object { Join-Path $testRoot "nonexistent-extra-$_.json" })
    $tooManyErr = $null
    try {
        & $installer -PackagePath $package -InstallRoot $testRoot -SkipRegistration -AdditionalFModelSettingsPaths $seventeenPaths | Out-Null
    } catch {
        $tooManyErr = $_.Exception.Message
    }
    if (!$tooManyErr -or !$tooManyErr.Contains('At most 16 additionalFModelSettingsPaths')) {
        throw "Expected upfront 16-file cap rejection for -AdditionalFModelSettingsPaths, got: $tooManyErr"
    }

    # 7. Legacy migration checks:
    #    (a) -ImportFModel -TrustSavedGameRoots without -MigrateLegacyRoots preserves static roots without guessing.
    #    (b) -MigrateLegacyRoots on trustSavedGameRoots=false WITHOUT -TrustSavedGameRoots MUST fail without mutating config.json.
    #    (c) -MigrateLegacyRoots WITH -TrustSavedGameRoots succeeds and prunes only specified roots (handling trailing slash & relative paths).
    $manualRoot = Join-Path $testRoot '手动目录-manual-root'
    New-Item -ItemType Directory -Path $manualRoot | Out-Null
    $legacyConfig = [pscustomobject]@{
        inputRoots = @($manualRoot, ($gameRoot + '\'), '.\.data\mappings')
        outputRoot = (Join-Path $testRoot 'Exports')
        oodleLibrary = $null
        fmodelSettingsPath = $savedSettings
        trustSavedGameRoots = $false
        maxSessions = 4; maxJobs = 32; maxBatchAssets = 500; maxReadBytes = 268435456; maxResponseChars = 100000
    }
    [IO.File]::WriteAllText($configPath, ($legacyConfig | ConvertTo-Json -Depth 10), $utf8NoBom)
    $beforeNoOptIn = [IO.File]::ReadAllBytes($configPath)
    $noOptInMigrateRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
    if ($noOptInMigrateRes.ExitCode -eq 0) { throw "Expected -MigrateLegacyRoots without -TrustSavedGameRoots on false config to fail, got: $($noOptInMigrateRes.Output)" }
    if ([Convert]::ToBase64String($beforeNoOptIn) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($configPath))) {
        throw 'Failed -MigrateLegacyRoots without -TrustSavedGameRoots mutated config.json.'
    }

    $legacyRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-ImportFModel', '-TrustSavedGameRoots', '-SkipRegistration')
    if ($legacyRes.ExitCode -ne 0) { throw "Opt-in dynamic import on legacy config failed: $($legacyRes.Output)" }
    $afterLegacyImport = Read-Utf8Json $configPath
    if ($afterLegacyImport.trustSavedGameRoots -ne $true -or @($afterLegacyImport.inputRoots).Count -ne 3) {
        throw 'Installer should enable trustSavedGameRoots without silently guessing/pruning static roots.'
    }

    & $installer -PackagePath $package -InstallRoot $testRoot -MigrateLegacyRoots @($gameRoot, $mappingRoot) -SkipRegistration
    $afterExplicitMigrate = Read-Utf8Json $configPath
    if (@($afterExplicitMigrate.inputRoots).Count -ne 1 -or $afterExplicitMigrate.inputRoots[0] -ne $manualRoot) {
        throw 'Explicit -MigrateLegacyRoots did not prune specified roots while preserving manual root.'
    }

    # 8. Runtime parity on -MigrateLegacyRoots (0 valid dirs fails, relative fmodelSettingsPath + 2 valid dirs succeeds, non-object/blank/wrong-case fails).
    $gameRoot2 = Join-Path $testRoot '测试游戏2-fake-game'
    New-Item -ItemType Directory -Path $gameRoot2 | Out-Null
    $zeroDirSettings = Join-Path $testRoot 'ZeroDirFModelSettings.json'
    [IO.File]::WriteAllText($zeroDirSettings, (@{ GameDirectory = $gameRoot; PerDirectory = @{} } | ConvertTo-Json -Depth 10), $utf8NoBom)
    $twoDirSettings = Join-Path $testRoot 'TwoDirFModelSettings.json'
    [IO.File]::WriteAllText($twoDirSettings, (@{
        GameDirectory = $gameRoot
        OutputDirectory = $testRoot
        PerDirectory = @{
            $gameRoot  = @{ GameName = 'Game1'; GameDirectory = $gameRoot;  UeVersion = 'GAME_UE5_8'; TexturePlatform = 0 }
            $gameRoot2 = @{ GameName = 'Game2'; GameDirectory = $gameRoot2; UeVersion = 'GAME_UE5_8'; TexturePlatform = 0 }
        }
    } | ConvertTo-Json -Depth 10), $utf8NoBom)

    $migBaseConfig = [pscustomobject]@{
        inputRoots = @($manualRoot, $gameRoot)
        outputRoot = (Join-Path $testRoot 'Exports')
        oodleLibrary = $null
        fmodelSettingsPath = $zeroDirSettings
        trustSavedGameRoots = $true
        maxSessions = 4; maxJobs = 32; maxBatchAssets = 500; maxReadBytes = 268435456; maxResponseChars = 100000
    }
    [IO.File]::WriteAllText($configPath, ($migBaseConfig | ConvertTo-Json -Depth 10), $utf8NoBom)
    $beforeZero = [IO.File]::ReadAllBytes($configPath)
    $zeroDirRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
    if ($zeroDirRes.ExitCode -eq 0) { throw "Expected migration with 0 valid saved dirs to fail, got: $($zeroDirRes.Output)" }
    if ([Convert]::ToBase64String($beforeZero) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($configPath))) {
        throw 'Failed 0-dir migration mutated config.json.'
    }

    $migBaseConfig.fmodelSettingsPath = '.\TwoDirFModelSettings.json'
    [IO.File]::WriteAllText($configPath, ($migBaseConfig | ConvertTo-Json -Depth 10), $utf8NoBom)
    $twoDirRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
    if ($twoDirRes.ExitCode -ne 0) { throw "Relative fmodelSettingsPath + 2 valid saved dirs migration failed: $($twoDirRes.Output)" }
    if (!$twoDirRes.Output.Contains('2 game folder(s) trusted via trustSavedGameRoots')) {
        throw "Expected 2 game folder(s) count in installer output: $($twoDirRes.Output)"
    }

    $nonObjectPerDirSettings = Join-Path $testRoot 'NonObjectPerDirSettings.json'
    [IO.File]::WriteAllText($nonObjectPerDirSettings, (@{ GameDirectory = $gameRoot; PerDirectory = @{ $gameRoot = 'not-an-object-entry' } } | ConvertTo-Json -Depth 10), $utf8NoBom)
    $wrongCaseSettings = Join-Path $testRoot 'WrongCasePerDir.json'
    [IO.File]::WriteAllText($wrongCaseSettings, (@{ GameDirectory = $gameRoot; perDirectory = @{ $gameRoot = @{ GameName = 'WrongCase'; GameDirectory = $gameRoot; UeVersion = 'GAME_UE5_8'; TexturePlatform = 0 } } } | ConvertTo-Json -Depth 10), $utf8NoBom)
    $blankSettings1 = Join-Path $testRoot 'BlankGameDir_0.json'
    [IO.File]::WriteAllText($blankSettings1, (@{ GameDirectory = $gameRoot; PerDirectory = @{ $gameRoot = @{ GameName = 'Blank'; GameDirectory = ''; UeVersion = 'GAME_UE5_8'; TexturePlatform = 0 } } } | ConvertTo-Json -Depth 10), $utf8NoBom)
    $blankSettings2 = Join-Path $testRoot 'BlankGameDir_3.json'
    [IO.File]::WriteAllText($blankSettings2, (@{ GameDirectory = $gameRoot; PerDirectory = @{ $gameRoot = @{ GameName = 'Spaces'; GameDirectory = '   '; UeVersion = 'GAME_UE5_8'; TexturePlatform = 0 } } } | ConvertTo-Json -Depth 10), $utf8NoBom)

    foreach ($badPath in @($nonObjectPerDirSettings, $wrongCaseSettings, $blankSettings1, $blankSettings2)) {
        $badCfg = [pscustomobject]@{
            inputRoots = @($manualRoot, $gameRoot)
            outputRoot = (Join-Path $testRoot 'Exports')
            oodleLibrary = $null
            fmodelSettingsPath = $badPath
            trustSavedGameRoots = $true
            maxSessions = 4; maxJobs = 32; maxBatchAssets = 500; maxReadBytes = 268435456; maxResponseChars = 100000
        }
        [IO.File]::WriteAllText($configPath, ($badCfg | ConvertTo-Json -Depth 10), $utf8NoBom)
        $beforeBad = [IO.File]::ReadAllBytes($configPath)
        $badRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
        if ($badRes.ExitCode -eq 0) { throw "Expected invalid settings '$badPath' migration to fail, got: $($badRes.Output)" }
        if ([Convert]::ToBase64String($beforeBad) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($configPath))) {
            throw "Failed migration for '$badPath' mutated config.json."
        }
    }

    # 9. Stream-bounded cumulative 64 MiB budget parity (3x15 MiB valid empty + 1x15 MiB corrupt JSON = 60 MiB -> 5th 15 MiB valid skipped).
    $cumPad = 'p' * (15 * 1024 * 1024)
    $cumSources = @()
    for ($ci = 0; $ci -lt 3; $ci++) {
        $p = Join-Path $testRoot "CumBudgetValidEmpty_$ci.json"
        [IO.File]::WriteAllText($p, "{`"Padding`":`"$cumPad`",`"PerDirectory`":{}}", $utf8NoBom)
        $cumSources += $p
    }
    $corruptBudgetFile = Join-Path $testRoot 'CumBudgetCorrupt_3.json'
    [IO.File]::WriteAllText($corruptBudgetFile, "{`"Padding`":`"$cumPad`",`"Broken`": ", $utf8NoBom)
    $cumSources += $corruptBudgetFile
    $fifthValidFile = Join-Path $testRoot 'CumBudgetFifthValid_4.json'
    $escapedGameRoot = $gameRoot.Replace('\', '\\')
    [IO.File]::WriteAllText($fifthValidFile, "{`"Padding`":`"$cumPad`",`"PerDirectory`":{`"$escapedGameRoot`":{`"GameName`":`"Fifth`",`"GameDirectory`":`"$escapedGameRoot`",`"UeVersion`":`"GAME_UE5_8`",`"TexturePlatform`":0}}}", $utf8NoBom)
    $cumSources += $fifthValidFile

    $cumBudgetConfig = [pscustomobject]@{
        inputRoots = @($manualRoot, $gameRoot)
        outputRoot = (Join-Path $testRoot 'Exports')
        oodleLibrary = $null
        fmodelSettingsPath = $cumSources[0]
        additionalFModelSettingsPaths = @($cumSources[1], $cumSources[2], $cumSources[3], $cumSources[4])
        trustSavedGameRoots = $true
        maxSessions = 4; maxJobs = 32; maxBatchAssets = 500; maxReadBytes = 268435456; maxResponseChars = 100000
    }
    [IO.File]::WriteAllText($configPath, ($cumBudgetConfig | ConvertTo-Json -Depth 10), $utf8NoBom)
    $beforeCumBudget = [IO.File]::ReadAllBytes($configPath)
    $cumBudgetRes = Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
    if ($cumBudgetRes.ExitCode -eq 0) { throw "Expected cumulative 64 MiB corrupt-JSON budget migration to fail, got: $($cumBudgetRes.Output)" }
    if ([Convert]::ToBase64String($beforeCumBudget) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($configPath))) {
        throw 'Failed cumulative 64 MiB corrupt-JSON budget migration mutated config.json.'
    }

    # 9b. Single shared 64 MiB cumulative settings budget across an entire static install (4x15 MiB additional = 60 MiB + 15 MiB static primary must fail 64 MiB limit).
    $sharedBudgetRoot = Join-Path $testRoot 'shared-budget-static-install'
    New-Item -ItemType Directory -Path $sharedBudgetRoot -Force | Out-Null
    $fourthValidEmpty = Join-Path $testRoot 'CumBudgetValidEmpty_3b.json'
    [IO.File]::WriteAllText($fourthValidEmpty, "{`"Padding`":`"$cumPad`",`"PerDirectory`":{}}", $utf8NoBom)
    $sharedBudgetErr = $null
    try {
        & $installer -PackagePath $package -InstallRoot $sharedBudgetRoot -FModelSettingsPath $fifthValidFile -AdditionalFModelSettingsPaths @($cumSources[0], $cumSources[1], $cumSources[2], $fourthValidEmpty) -SkipRegistration | Out-Null
    } catch {
        $sharedBudgetErr = $_.Exception.Message
    }
    if (!$sharedBudgetErr -or !$sharedBudgetErr.Contains('64 MiB')) {
        throw "Expected shared 64 MiB cumulative budget failure across static primary + additional settings, got: $sharedBudgetErr"
    }
    if (Test-Path -LiteralPath (Join-Path $sharedBudgetRoot 'config.json')) {
        throw 'Failed shared 64 MiB static budget check wrote config.json.'
    }

    # 10. Dual-host sequential verification (PS 5.1 then PS 7, with immediate case-sensitive -cne check after each host):
    #     (a) Single-object top-level JSON array [{...}] must be rejected on both hosts.
    $topLevelArraySettings = Join-Path $testRoot 'TopLevelSingleObjectArray.json'
    $arrayJson = "[{`"GameDirectory`":`"$escapedGameRoot`",`"PerDirectory`":{`"$escapedGameRoot`":{`"GameName`":`"ArrayGame`",`"GameDirectory`":`"$escapedGameRoot`",`"UeVersion`":`"GAME_UE5_8`",`"TexturePlatform`":0}}}]"
    [IO.File]::WriteAllText($topLevelArraySettings, $arrayJson, $utf8NoBom)
    $arrayProvConfig = [pscustomobject]@{
        inputRoots = @($manualRoot, $gameRoot)
        outputRoot = (Join-Path $testRoot 'Exports')
        oodleLibrary = $null
        fmodelSettingsPath = $topLevelArraySettings
        trustSavedGameRoots = $true
        maxSessions = 4; maxJobs = 32; maxBatchAssets = 500; maxReadBytes = 268435456; maxResponseChars = 100000
    }
    [IO.File]::WriteAllText($configPath, ($arrayProvConfig | ConvertTo-Json -Depth 10), $utf8NoBom)
    $beforeArray = [IO.File]::ReadAllBytes($configPath)
    foreach ($hostName in @('PS 5.1', 'PS 7')) {
        $res = if ($hostName -eq 'PS 5.1') {
            Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
        } else {
            Invoke-Pwsh7InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
        }
        if ($res.ExitCode -eq 0) { throw "Expected top-level single-object JSON array migration to fail on ${hostName}, got: $($res.Output)" }
        if ([Convert]::ToBase64String($beforeArray) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($configPath))) {
            throw "Failed top-level JSON array migration on $hostName mutated config.json."
        }
    }

    #     (b) Invalid UTF-8 bytes in a 15 MiB 4th source must still consume cumulative 64 MiB budget on both PS 5.1 and PS 7.
    $invalidUtf8File = Join-Path $testRoot 'CumBudgetInvalidUtf8_3.json'
    $prefixInvalidBytes = [byte[]](0x80, 0xFF, 0x80, 0xC3, 0x28, 0x7B, 0x22, 0x42, 0x61, 0x64, 0x22, 0x3A)
    $padBytes = [Text.Encoding]::ASCII.GetBytes($cumPad)
    $combinedBytes = New-Object byte[] ($prefixInvalidBytes.Length + $padBytes.Length)
    [Buffer]::BlockCopy($prefixInvalidBytes, 0, $combinedBytes, 0, $prefixInvalidBytes.Length)
    [Buffer]::BlockCopy($padBytes, 0, $combinedBytes, $prefixInvalidBytes.Length, $padBytes.Length)
    [IO.File]::WriteAllBytes($invalidUtf8File, $combinedBytes)
    $invalidUtf8Config = [pscustomobject]@{
        inputRoots = @($manualRoot, $gameRoot)
        outputRoot = (Join-Path $testRoot 'Exports')
        oodleLibrary = $null
        fmodelSettingsPath = $cumSources[0]
        additionalFModelSettingsPaths = @($cumSources[1], $cumSources[2], $invalidUtf8File, $cumSources[4])
        trustSavedGameRoots = $true
        maxSessions = 4; maxJobs = 32; maxBatchAssets = 500; maxReadBytes = 268435456; maxResponseChars = 100000
    }
    [IO.File]::WriteAllText($configPath, ($invalidUtf8Config | ConvertTo-Json -Depth 10), $utf8NoBom)
    $beforeInvalidUtf8 = [IO.File]::ReadAllBytes($configPath)
    foreach ($hostName in @('PS 5.1', 'PS 7')) {
        $res = if ($hostName -eq 'PS 5.1') {
            Invoke-InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
        } else {
            Invoke-Pwsh7InstallerCapture @('-PackagePath', $package, '-InstallRoot', $testRoot, '-MigrateLegacyRoots', $gameRoot, '-SkipRegistration')
        }
        if ($res.ExitCode -eq 0) { throw "Expected invalid-UTF8 64 MiB cumulative budget migration to fail on ${hostName}, got: $($res.Output)" }
        if ([Convert]::ToBase64String($beforeInvalidUtf8) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($configPath))) {
            throw "Failed invalid-UTF8 64 MiB budget migration on $hostName mutated config.json."
        }
    }

    Write-Host 'Installer checks passed: default static trustSavedGameRoots=false, opt-in -TrustSavedGameRoots, static+dynamic corrupt-JSON redaction, strict JSON boolean check, upfront 16-path cap, UTF-8/CJK paths, explicit -MigrateLegacyRoots, runtime parity, and dual-host PS 5.1 + PS 7 top-level array & invalid-UTF8 64 MiB budget checks.'
} finally {
    $resolved = [IO.Path]::GetFullPath($testRoot)
    $allowed = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts')) + [IO.Path]::DirectorySeparatorChar
    if (!$resolved.StartsWith($allowed, [StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing unsafe test cleanup.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
