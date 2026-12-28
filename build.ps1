$ref = "C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $csc)) {
    Write-Host "找不到 csc.exe，检查一下 .NET Framework 装没装" -ForegroundColor Red
    exit 1
}

& $csc /nologo /target:winexe `
    /out:"i-Zijin-Assistant.exe" `
    /win32icon:izijin-icon.ico `
    /r:"$ref\PresentationFramework.dll" `
    /r:"$ref\PresentationCore.dll" `
    /r:"$ref\WindowsBase.dll" `
    /r:"$ref\System.Xaml.dll" `
    iZijinAssistant.cs

if ($LASTEXITCODE -eq 0) {
    $exe = Get-Item "i-Zijin-Assistant.exe"
    Write-Host "编译完成: $($exe.Name)  $([math]::Round($exe.Length / 1KB)) KB" -ForegroundColor Green
} else {
    Write-Host "编译失败" -ForegroundColor Red
}