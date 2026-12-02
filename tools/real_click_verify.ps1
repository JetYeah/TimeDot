# real_click_verify.ps1 — 真实交互链验证:小条/球真点→环形→扇区→环带像素取证→窗内空白收起
# 用法: powershell -File real_click_verify.ps1 [-Exe <path>] ;默认 dist 发布版
param([string]$Exe = 'd:\ClaudeCode\TimeDot-main\dist\TimeDot.exe')
[Console]::OutputEncoding = [Text.Encoding]::UTF8
Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class R {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll")] public static extern IntPtr PostMessage(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr e);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public static IntPtr FindMain(uint pid) {
        IntPtr found = IntPtr.Zero;
        EnumProc cb = delegate(IntPtr h, IntPtr l) {
            uint wp; GetWindowThreadProcessId(h, out wp);
            if (wp == pid) { var sb = new StringBuilder(256); GetClassName(h, sb, 256);
                if (sb.ToString().StartsWith("HwndWrapper[")) { found = h; return false; } }
            return true;
        };
        EnumWindows(cb, IntPtr.Zero);
        return found;
    }
    public static IntPtr FindRender(IntPtr parent) {
        IntPtr found = IntPtr.Zero;
        EnumProc cb = delegate(IntPtr h, IntPtr l) {
            var sb = new StringBuilder(256); GetClassName(h, sb, 256);
            if (sb.ToString() == "Chrome_RenderWidgetHostHWND") { found = h; return false; }
            return true;
        };
        EnumChildWindows(parent, cb, IntPtr.Zero);
        return found;
    }
    public static void Click(IntPtr h, int x, int y) {
        IntPtr lp = (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
        PostMessage(h, 0x0201, (IntPtr)0x0001, lp);
        System.Threading.Thread.Sleep(90);
        PostMessage(h, 0x0202, IntPtr.Zero, lp);
    }
    public static void RealClick(int x, int y) {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(120);
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(60);
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
    }
    public static string Rect(IntPtr h) {
        RECT r; GetWindowRect(h, out r);
        return string.Format("({0},{1})-({2},{3}) {4}x{5}", r.Left, r.Top, r.Right, r.Bottom, r.Right - r.Left, r.Bottom - r.Top);
    }
}
'@
$cfg = Get-Content "$env:APPDATA\TimeDot\config.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$bx = [int]$cfg.BallX; $by = [int]$cfg.BallY
Get-Process TimeDot -ErrorAction SilentlyContinue | Stop-Process -Force -Confirm:$false
Start-Sleep -Milliseconds 800
$p = Start-Process $Exe -PassThru
Start-Sleep -Seconds 12
$main = [R]::FindMain([uint32]$p.Id)
Write-Host ("启动主窗: " + [R]::Rect($main) + " (DockSide=right → 10x72 小条)")
# 0) 真点小条唤出球
$sr = New-Object R+RECT
[R]::GetWindowRect($main, [ref]$sr) | Out-Null
[R]::RealClick((($sr.Left + $sr.Right) / 2), (($sr.Top + $sr.Bottom) / 2))
Start-Sleep -Milliseconds 1000
$rwh = [R]::FindRender($main)
$rr = New-Object R+RECT
[R]::GetWindowRect($rwh, [ref]$rr) | Out-Null
Write-Host ("唤出后主窗: " + [R]::Rect($main) + " (期望 ~72x72 球)")
# 1) 球心真点(PostMessage 到渲染窗,相对坐标) → 环形
$bcx = ($rr.Left + $rr.Right) / 2; $bcy = ($rr.Top + $rr.Bottom) / 2
[R]::Click($rwh, ($bcx - $rr.Left), ($bcy - $rr.Top))
Start-Sleep -Milliseconds 900
Write-Host ("点球后主窗: " + [R]::Rect($main) + " (自由态窗恒 252,环与否看下方像素)")
# 3) 环带像素取证:截主窗区域数暖色(WebView2 真实渲染;自由态窗恒 252,矩形分不出球/环,只能像素)
Add-Type -AssemblyName System.Drawing
function RingWarm() {
    $mr = New-Object R+RECT
    [R]::GetWindowRect($main, [ref]$mr) | Out-Null
    $bmp = New-Object System.Drawing.Bitmap(($mr.Right - $mr.Left), ($mr.Bottom - $mr.Top))
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($mr.Left, $mr.Top, 0, 0, $bmp.Size)
    $g.Dispose()
    $w = 0; $ccx = $bmp.Width / 2; $ccy = $bmp.Height / 2
    for ($y = 0; $y -lt $bmp.Height; $y += 2) { for ($x = 0; $x -lt $bmp.Width; $x += 2) {
        $d = [Math]::Sqrt(($x - $ccx) * ($x - $ccx) + ($y - $ccy) * ($y - $ccy))
        if ($d -ge 55 -and $d -le 95) { $c = $bmp.GetPixel($x, $y); if ($c.R -ge 210 -and $c.G -ge 205 -and $c.B -ge 185) { $w++ } }
    } }
    $bmp.Dispose()
    return $w
}
$warm = RingWarm
Write-Host ("环带暖色像素: $warm (期望 >1000 = 环真实渲染)")
# 4) Esc 收环 → 像素应归零
[R]::PostMessage($main, 0x0100, [IntPtr]0x1B, [IntPtr]0) | Out-Null
[R]::PostMessage($main, 0x0101, [IntPtr]0x1B, [IntPtr]0) | Out-Null
Start-Sleep -Milliseconds 1200
$warm2 = RingWarm
Write-Host ("Esc 后环带暖色: $warm2 (期望 <100 = 已收环)")
# 5) 再开环 → 顶扇区真点 → 面板(矩形 != 252 才算开)
[R]::GetWindowRect($rwh, [ref]$rr) | Out-Null
[R]::Click($rwh, ($rr.Right - $rr.Left) / 2, ($rr.Bottom - $rr.Top) / 2)
Start-Sleep -Milliseconds 900
$mr0 = New-Object R+RECT
[R]::GetWindowRect($main, [ref]$mr0) | Out-Null
$rcx = ($mr0.Left + $mr0.Right) / 2; $rcy = ($mr0.Top + $mr0.Bottom) / 2
[R]::GetWindowRect($rwh, [ref]$rr) | Out-Null
[R]::Click($rwh, ($rcx - $rr.Left), ($rcy - 104 - $rr.Top))
Start-Sleep -Milliseconds 1200
Write-Host ("点扇区后主窗: " + [R]::Rect($main) + " (期望 != 252x252 = 面板已开)")
# 6) 真实鼠标点空白 → 面板失焦收起
[R]::RealClick(300, 600)
Start-Sleep -Milliseconds 1500
Write-Host ("真点空白后主窗: " + [R]::Rect($main) + " (期望回 252x252 自由态)")
Stop-Process -Id $p.Id -Force -Confirm:$false
Write-Host done