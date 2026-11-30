param([int]$Pid2, [string]$Out)
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public class W { [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out R r);
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
public struct R { public int L,T,Rr,B; } }
"@
[W]::SetProcessDPIAware() | Out-Null
$p = Get-Process -Id $Pid2; [W]::SetWindowPos($p.MainWindowHandle, [IntPtr](-1), 0,0,0,0, 0x13) | Out-Null; Start-Sleep -Milliseconds 300; $r = New-Object W+R; [W]::GetWindowRect($p.MainWindowHandle, [ref]$r) | Out-Null
$w=$r.Rr-$r.L; $h=$r.B-$r.T
$bmp = New-Object System.Drawing.Bitmap $w,$h; $g=[System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r.L,$r.T,0,0,(New-Object System.Drawing.Size $w,$h)); $bmp.Save($Out)
"$w x $h"
