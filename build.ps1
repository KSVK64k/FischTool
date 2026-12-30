# Rebuilds "Fisch Auto Fisher.exe" from App.cs, CatchReader.cs and Fisher.cs with the compiler included in Windows.
param([string]$Out = "$PSScriptRoot\Fisch Auto Fisher.exe")
$net = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
# Windows' own text recognition, used to read catches
$winrt = 'Foundation', 'Media', 'Graphics', 'Storage', 'Globalization' | ForEach-Object { "/r:$env:WINDIR\System32\WinMetadata\Windows.$_.winmd" }
$facade = (Get-ChildItem "$env:WINDIR\Microsoft.NET\assembly\GAC_MSIL\System.Runtime" -Recurse -Filter System.Runtime.dll | Select-Object -First 1).FullName
& "$net\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$Out" "/win32icon:$PSScriptRoot\app.ico" "/lib:$net,$net\WPF" `
    /r:PresentationCore.dll /r:PresentationFramework.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:System.Web.Extensions.dll /r:System.Drawing.dll `
    /r:UIAutomationTypes.dll /r:System.Runtime.WindowsRuntime.dll "/r:$facade" $winrt "$PSScriptRoot\App.cs" "$PSScriptRoot\CatchReader.cs" "$PSScriptRoot\Fisher.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
"Built $Out"
