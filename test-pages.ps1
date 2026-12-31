$ErrorActionPreference='Stop'
$assembly=[Reflection.Assembly]::LoadFile((Resolve-Path "$PSScriptRoot/sap-gui-mcp.exe").Path)
$join=$assembly.GetType('Server+Panel').GetMethod('Assemble',[Reflection.BindingFlags]'Static,Public')
$utf8=[Text.UTF8Encoding]::new($false)
$text=('AB'+[char]0x0416+[char]0x20AC)*600000
$json='{"PROTOCOL":"smd-mcp/1","REVISION":4,"VALUE":"'+$text+'"}'
$bytes=$utf8.GetBytes($json)
[string[]]$pages=@(for($i=0;$i -lt $bytes.Length;$i+=196608){
 @{PROTOCOL='smd-page/1';REVISION=4;TOTAL=$bytes.Length;OFFSET=$i;PAYLOAD=[Convert]::ToBase64String($bytes,$i,[Math]::Min(196608,$bytes.Length-$i))}|ConvertTo-Json -Compress
})
$script:index=2
$next=[Func[string]]{$script:index=($script:index+1)%$pages.Count;return $pages[$script:index]}
$result=$join.Invoke($null,@($pages[2],$next,'smd-mcp/1'))
if($result['VALUE'] -cne $text){throw 'Corrupt payload'}
$rejected=$false
try{$join.Invoke($null,@($pages[0],[Func[string]]{return $pages[0]},'smd-mcp/1'))}catch{if($_.Exception.GetBaseException().Message -eq 'Page sequence changed'){$rejected=$true}else{throw}}
if(!$rejected){throw 'Duplicate page accepted'}
"Passed: $($pages.Count) pages, $($bytes.Length) UTF-8 bytes, duplicate page rejected"

