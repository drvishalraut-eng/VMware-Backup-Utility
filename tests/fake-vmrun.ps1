$a = $args
$t = Split-Path $PSCommandPath
$i = if ($a -contains '-p') { [array]::IndexOf($a,'-p') + 2 } else { 4 }
$cmd = $a[$i]; $vm = $a[$i+1]
$run = @(Get-Content "$t\running.txt" | ? {$_})
switch ($cmd) {
 'list' { "Total running VMs: $($run.Count)"; $run }
 'listRegisteredVM' { $r=@(Get-Content "$t\state.txt"); "Total registered VMs: $($r.Count)"; $r }
 'stop' { Set-Content "$t\running.txt" (@($run | ? {$_ -ne $vm})) ; 'ok' }
 'start' { Set-Content "$t\running.txt" (@($run)+$vm); 'ok' }
 'getGuestIPAddress' { '127.0.0.1' }
 'checkToolsState' { 'running' }
 default { Write-Error "unknown $cmd"; exit 1 }
}


