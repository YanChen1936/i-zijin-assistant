$ref = "C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $csc)) {
    Write-Host "找不到 csc.exe，检查一下 .NET Framework 装没装" -ForegroundColor Red
    exit 1
}

# /noconfig 必须带：否则 csc.rsp 里的默认引用会和下面显式引用的 4.8 引用程序集撞成 CS1703
# /win32icon 必须带：漏了 exe 就没有文件图标
# System.Drawing + System.Windows.Forms：托盘 NotifyIcon 用
& $csc /nologo /noconfig /target:winexe /platform:anycpu /optimize+ `
    /out:"i-Zijin-Assistant.exe" `
    /win32icon:izijin-icon.ico `
    /r:"$ref\System.dll" `
    /r:"$ref\System.Core.dll" `
    /r:"$ref\System.Security.dll" `
    /r:"$ref\WindowsBase.dll" `
    /r:"$ref\PresentationCore.dll" `
    /r:"$ref\PresentationFramework.dll" `
    /r:"$ref\System.Xaml.dll" `
    /r:"$ref\System.Drawing.dll" `
    /r:"$ref\System.Windows.Forms.dll" `
    iZijinAssistant.cs

if ($LASTEXITCODE -eq 0) {
    $exe = Get-Item "i-Zijin-Assistant.exe"
    Write-Host "编译完成: $($exe.Name)  $([math]::Round($exe.Length / 1KB)) KB" -ForegroundColor Green
} else {
    Write-Host "编译失败" -ForegroundColor Red
}
