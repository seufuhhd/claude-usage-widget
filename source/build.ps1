# Builds ClaudeUsageWidgetSetup.exe with the C# compiler that comes with Windows; there is nothing to install first.
# Run it with:  powershell -ExecutionPolicy Bypass -File build.ps1
param([string]$Out = (Join-Path (Split-Path $PSScriptRoot) 'ClaudeUsageWidgetSetup.exe'))
$ErrorActionPreference = 'Stop'

$net = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$wpf = "$net\WPF"
$icon = "$PSScriptRoot\installer\app.ico"
$temp = Join-Path ([IO.Path]::GetTempPath()) "claude-usage-widget-build-$PID"
New-Item -ItemType Directory -Force $temp | Out-Null
try {
    & "$net\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /warn:4 "/win32icon:$icon" "/out:$temp\UsageTaskbar.exe" `
        /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
        /reference:System.Web.Extensions.dll "/reference:$wpf\UIAutomationClient.dll" "/reference:$wpf\UIAutomationTypes.dll" `
        "/reference:$wpf\WindowsBase.dll" "$PSScriptRoot\widget\*.cs"
    if ($LASTEXITCODE) { throw 'The widget did not compile.' }

    & "$net\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /warn:4 "/win32icon:$icon" "/out:$Out" `
        /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
        "/resource:$temp\UsageTaskbar.exe,widget.exe" "/resource:$PSScriptRoot\addon\.claude-plugin\plugin.json,plugin.json" `
        "/resource:$PSScriptRoot\addon\hooks\hooks.json,hooks.json" "/resource:$PSScriptRoot\addon\hooks\register.ts,register.ts" `
        "$PSScriptRoot\installer\Setup.cs"
    if ($LASTEXITCODE) { throw 'The installer did not compile.' }
    "Built $Out"
}
finally { Remove-Item $temp -Recurse -Force }
