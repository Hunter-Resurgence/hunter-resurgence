# Connection lost, server errors, proxies and slow lines, against the fake GitHub.
$Good = "$Work\good.exe"
$Base = 'fake'; Use-Fake

Case 'Connection' 'Undisturbed download' { Set-Plan @{ file = $Good }; Assert-Installs }
Case 'Connection' 'Lost in the middle, back at once: the download continues' {
    Set-Plan @{ file = $Good; faults = @(@{ cut = 1000000 }) }
    Assert-Installs; $asked = Get-Asked
    Assert ($asked.Count -eq 2 -and $asked[1].range -match '^bytes=\d{6,}-$') "asked: $($asked | ConvertTo-Json -Compress)"
    "second request: Range $($asked[1].range)"
}
Case 'Connection' 'Lost in the middle and not back within 10 s: Continue goes on from the same byte' {
    Set-Plan @{ file = $Good; faults = @(@{ cut = 1000000 }, @{ status = 503 }, @{ status = 503 }, @{ status = 503 }) }
    $p = Start-Installer; $w = Get-Window $p.Id
    $text = Wait-Text $w 'The download stopped' 40
    Push-Button $w '^Continue$'
    $code = Wait-End $p; $asked = Get-Asked
    Assert ($code -eq 0 -and (Get-Ran).Count -eq 1 -and $asked[-1].range -match '^bytes=\d{6,}-$') "exit code $code, asked: $($asked | ConvertTo-Json -Compress)"
    Assert-Clean
    "window: `"$text`"; after Continue: Range $($asked[-1].range), exit code 0"
}
Case 'Connection' 'A new release comes out during a broken download: starts over with the new file' {
    Set-Plan @{ file = $Good; faults = @(@{ cut = 1000000 }, @{ status = 503 }, @{ status = 503 }, @{ status = 503 }) }
    $p = Start-Installer; $w = Get-Window $p.Id
    [void](Wait-Text $w 'The download stopped' 40)
    Set-Plan @{ file = "$Work\renewed.exe"; version = '10.0.0' }
    Push-Button $w '^Continue$'
    Assert ((Wait-End $p) -eq 0 -and (Get-Ran).Count -eq 1) 'did not install'; Assert-Clean
    'the new file ran, exit code 0'
}
Case 'Connection' 'Line stands still for 45 s in the middle (a VPN that hangs)' {
    Set-Plan @{ file = $Good; faults = @(@{ stall = 1000000; ms = 45000 }) }
    Assert-Installs -Seconds 120; "requests: $((Get-Asked | ForEach-Object { $_.range ?? 'from the start' }) -join ', ')"
}
Case 'Connection' 'Slow line: 64 KB/s, every answer 1.5 s late (VPN-like)' {
    Set-Plan @{ file = $Good; rate = 65536; delay = 1500 }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    Assert-Installs -Seconds 180; "took $([int]$watch.Elapsed.TotalSeconds) s, requests: $((Get-Asked).Count)"
}
foreach ($s in 403, 404, 451) { Case 'Server says no' "$s" { Set-Plan @{ file = $Good; always = @{ status = $s } }; Assert-Error "can't be reached.*Error code: $s" -Picture "error-$s"; "requests: $((Get-Asked).Count)" } }
foreach ($s in 429, 500, 503) {
    Case 'Server says no' "$s twice, then the file" { Set-Plan @{ file = $Good; faults = @(@{ status = $s }, @{ status = $s }) }; Assert-Installs; "requests: $((Get-Asked).Count)" }
    Case 'Server says no' "$s every time" { Set-Plan @{ file = $Good; always = @{ status = $s } }; Assert-Error "can't be reached.*Error code: $s"; "requests: $((Get-Asked).Count)" }
}
Case 'Server says no' '503 every time, then the server is back: Try again installs' {
    Set-Plan @{ file = $Good; always = @{ status = 503 } }
    $p = Start-Installer; $w = Get-Window $p.Id
    [void](Wait-Text $w "can't be reached" 40)
    Set-Plan @{ file = $Good }
    Push-Button $w '^Try again$'
    Assert ((Wait-End $p) -eq 0 -and (Get-Ran).Count -eq 1) 'did not install'; Assert-Clean
    'exit code 0, the Setup ran'
}
Case 'Wrong server' 'A certificate Windows does not trust (somebody in between)' { Set-Plan @{ file = $Good; untrusted = $true }; Assert-Error "can't be reached.*Error code: 12175" -Picture 'error-certificate'; Assert (-not (Get-Asked)) 'it asked for the file'; 'no request got through' }
Case 'Wrong server' 'A redirect to an address without https' { Set-Plan @{ file = $Good; always = @{ location = 'http://127.0.0.1:8081/log' } }; Assert-Error "can't be reached" }

function Set-Hosts([string]$Address) { [IO.File]::WriteAllText($HostsFile, "$HostsBefore`r`n$Address github.com`r`n$Address release-assets.githubusercontent.com`r`n"); Clear-DnsClientCache }
Case 'Address unreachable' 'Nobody answers there (connection refused)' { Set-Hosts '127.0.0.9'; $watch = [Diagnostics.Stopwatch]::StartNew(); Assert-Error "can't be reached" -Seconds 120; "after $([int]$watch.Elapsed.TotalSeconds) s" }
Case 'Address unreachable' 'Packets vanish (a firewall that drops them)' { Set-Hosts '192.0.2.1'; $watch = [Diagnostics.Stopwatch]::StartNew(); Assert-Error "can't be reached" -Seconds 180; "after $([int]$watch.Elapsed.TotalSeconds) s" }
Case 'Address unreachable' 'The name is not found (DNS blocks GitHub)' {
    Add-DnsClientNrptRule -Namespace 'github.com' -NameServers '127.0.0.9'
    try { Use-Real; $watch = [Diagnostics.Stopwatch]::StartNew(); Assert-Error "can't be reached" -Seconds 180; "after $([int]$watch.Elapsed.TotalSeconds) s" } finally { Get-DnsClientNrptRule | Remove-DnsClientNrptRule -Force; Clear-DnsClientCache }
}

$Internet = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
function With-Proxy([hashtable]$Settings, [scriptblock]$Do) {
    foreach ($s in $Settings.GetEnumerator()) { Set-ItemProperty $Internet $s.Key $s.Value }
    try { Set-Hosts '127.0.0.9'; & $Do } finally { Set-ItemProperty $Internet ProxyEnable 0; Remove-ItemProperty $Internet ProxyServer, AutoConfigURL -ErrorAction Ignore }
}
Case 'Proxy' 'Windows proxy setting, the only way out' {
    Set-Plan @{ file = $Good }
    With-Proxy @{ ProxyEnable = 1; ProxyServer = '127.0.0.1:8888' } { Assert-Installs; "the proxy was asked for $((Get-Asked | Where-Object proxy | ForEach-Object connect) -join ', ')" }
}
Case 'Proxy' 'Proxy that wants a name and a password' {
    Set-Plan @{ file = $Good }
    With-Proxy @{ ProxyEnable = 1; ProxyServer = '127.0.0.1:8889' } { Assert-Error "can't be reached" -Seconds 60 -Picture 'error-proxy-sign-in'; 'there is no sign-in window: the player gets the error page with the button to the download page' }
}
Case 'Proxy' 'Proxy that is not there (left over from a VPN)' {
    Set-Plan @{ file = $Good }
    With-Proxy @{ ProxyEnable = 1; ProxyServer = '127.0.0.1:8890' } { Assert-Error "can't be reached" -Seconds 120 }
}
