# Compiles every al_impostor_batch variant x stage with the right pass defines.
$base = @('al_impostor_batch', 'al_impostor_batch_constant_output', 'al_impostor_batch_gbuffer',
          'al_impostor_batch_overdraw', 'al_impostor_batch_pointlight', 'al_impostor_batch_shadowmap')
$passOf = @{
    'al_impostor_batch'                 = ''
    'al_impostor_batch_constant_output' = 'CONSTANT_OUTPUT_PASS'
    'al_impostor_batch_gbuffer'         = 'GBUFFER_PASS'
    'al_impostor_batch_overdraw'        = 'OVERDRAW_PASS'
    'al_impostor_batch_pointlight'      = 'POINTLIGHT_SHADOWMAP_PASS'
    'al_impostor_batch_shadowmap'       = 'SHADOWMAP_PASS'
}
$failures = 0
foreach ($n in $base) {
    $p = $passOf[$n]
    foreach ($stage in @(@('main_vs', 'vs_5_0', 'VERTEX_SHADER'), @('main_ps', 'ps_5_0', 'PIXEL_SHADER'))) {
        $defines = "VERTEX_DECLARATION=VDECL_REGULAR;USE_DIRECTX11=1;$($stage[2])=1"
        if ($p) { $defines = "$($p)=1;$defines" }
        $source = "$env:BANNERLORD_GAME_DIR\Shaders\Sources\$n.rs"
        $result = powershell -ExecutionPolicy Bypass -File "$PSScriptRoot\Compile-check.ps1" -SourcePath $source -EntryPoint $stage[0] -Target $stage[1] -Defines $defines
        $ok = ($result -join "`n") -match "HRESULT: 0x00000000"
        if (-not $ok) { $failures++; Write-Host "$n.$($stage[0]): FAIL" }
        else { Write-Host "$n.$($stage[0]): OK" }
        if (-not $ok) { Write-Host ($result -join "`n") }
    }
}
Write-Host "==== failures: $failures ===="
