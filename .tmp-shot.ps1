Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$p = Start-Process -FilePath "E:\01-我的应用\21-QR远程桌面工具\src\RemoteDesk.App\bin\Release\net10.0-windows\RemoteDeskQR.exe" -PassThru
Start-Sleep -Seconds 6
$b = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($b.Left, $b.Top, 0, 0, $bmp.Size)
$bmp.Save("E:\01-我的应用\21-QR远程桌面工具\.tmp-test\shot1.png", [System.Drawing.Imaging.ImageFormat]::Png)
"pid=$($p.Id) size=$($b.Width)x$($b.Height)"
