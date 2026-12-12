param(
 [Parameter(Mandatory)][int]$Connection,
 [Parameter(Mandatory)][int]$Session,
 [Parameter(Mandatory)][string]$Program,
 [Parameter(Mandatory)][int]$Line,
 [Parameter(Mandatory)][string]$OutputPath,
 [ValidateRange(1,1000)][int]$Count=1000
)
$ErrorActionPreference='Stop'
$utf8=[Text.UTF8Encoding]::new($false)
$process=New-Object System.Diagnostics.Process
$process.StartInfo.FileName=Join-Path $PSScriptRoot 'sap-gui-mcp.exe'
$process.StartInfo.UseShellExecute=$false
$process.StartInfo.RedirectStandardInput=$true
$process.StartInfo.RedirectStandardOutput=$true
$process.StartInfo.StandardOutputEncoding=$utf8
$process.StartInfo.CreateNoWindow=$true
$stream=[IO.File]::Open($OutputPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
$clock=[Diagnostics.Stopwatch]::new()
$completed=0
$positions=0
try {
 [void]$process.Start()
 for($i=0;$i -le $Count;$i++){
  $paramsMap=@{connection=$Connection;session=$Session}
  $tool='smd_state'
  if($i){
   $paramsMap.action='F5'
   $paramsMap.revision=$state.REVISION
   $tool='smd_step'
  }
  $req=@{jsonrpc='2.0';id=$i;method='tools/call';params=@{name=$tool;arguments=$paramsMap}}|ConvertTo-Json -Depth 5 -Compress
  $process.StandardInput.WriteLine($req)
  $response=$process.StandardOutput.ReadLine()|ConvertFrom-Json
  if(!$response -or $response.error -or $response.id -ne $i){throw 'Invalid MCP response'}
  if($response.result.isError){throw $response.result.content[0].text}
  $raw=$response.result.content[0].text
  $state=($raw|ConvertFrom-Json).state
  if($state.PROTOCOL -ne 'smd-mcp/1'){throw 'Expected MCP panel'}
  if(!$i -and ($state.STACK[0].PROGRAM -ne $Program -or $state.STACK[0].LINE -ne $Line)){throw 'Unexpected start'}
  $bytes=$utf8.GetBytes($raw+[char]10)
  $stream.Write($bytes,0,$bytes.Length)
  $stream.Flush($true)
  if(!$i){$clock.Start()}else{
   if($state.REVISION -ne ($paramsMap.revision+1)){throw 'Unexpected revision'}
   $completed++
   $positions+=$state.MCP_TRACE.Count
   if($i -eq 5 -or $i%100 -eq 0){"F5=$i positions=$positions elapsed_ms=$($clock.ElapsedMilliseconds) method=$($state.STACK[0].EVENTNAME)"}
  }
  if($state.STATUS -ne 'stopped' -or ($i -and $state.REASON -ne 'step')){break}
 }
}finally{
 $clock.Stop()
 "F5=$completed positions=$positions elapsed_ms=$($clock.ElapsedMilliseconds) bytes=$($stream.Length) status=$($state.STATUS) reason=$($state.REASON)"
 $stream.Dispose()
 $process.StandardInput.Close()
 $process.Dispose()
}
