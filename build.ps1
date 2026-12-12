$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /platform:x86 /nologo /r:System.Web.Extensions.dll /r:Microsoft.CSharp.dll /out:sap-gui-mcp.exe Server.cs Report.cs
if ($LASTEXITCODE) { throw "Compilation failed" }
