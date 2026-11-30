<#
.SYNOPSIS
    Screenshot the desktop head (UI regression / documentation evidence).

.DESCRIPTION
    Launches DshRemote.App.Desktop through `dotnet <dll>`, waits for its window, brings it to the front and
    copies the window rectangle to a PNG, then closes it.

    The whole state tree (settings, pairing, cache, attention) is redirected to -StateDir through
    DSHREMOTE_STATE_DIR, so runs are deterministic and the real %LocalAppData%\DshRemote is never touched.
    -ResetState starts from a clean slate (cold start: no cached list, everything read).

    Notes learned the hard way on this machine:
      * launch through `dotnet <dll>` with redirected stdio (the WinExe path blocks the caller here);
      * resolve the HWND from the process handle (Process.MainWindowHandle) — FindWindow by title returns 0;
      * SetForegroundWindow alone can lose to another app, so the window is made topmost before capture and
        the script refuses to capture if it still is not the foreground window.

.EXAMPLE
    pwsh -File scripts/capture-ui-screenshot.ps1 -OutPath docs/design/session-states/app-running.png -ResetState

.EXAMPLE
    # Chat page with a pending approval
    pwsh -File scripts/capture-ui-screenshot.ps1 -Arguments --demo-chat-approval -OutPath _scratch/approval.png
#>
param(
    [string]$OutPath = '_scratch/ui-check/list.png',
    [string]$Arguments = '--demo',
    [int]$WaitSeconds = 12,
    [string]$ClickAt = '',
    [string]$Keys = '',
    [switch]$ResetState,
    [string]$StateDir = '_scratch/ui-check/state'
)

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Win {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
}
'@

# Isolate the whole state tree (settings/pairing/cache/attention) so screenshots are deterministic and the
# user's real DshRemote state is never touched.
$stateRoot = [System.IO.Path]::GetFullPath((Join-Path (Get-Location) $StateDir))
if ($ResetState -and (Test-Path $stateRoot)) { Remove-Item $stateRoot -Recurse -Force }
New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null
$env:DSHREMOTE_STATE_DIR = $stateRoot

$dll = (Resolve-Path "app\src\DshRemote.App.Desktop\bin\Debug\net10.0\DshRemote.App.Desktop.dll").Path
$out = Join-Path (Get-Location) '_scratch/ui-check/app.out.txt'
$err = Join-Path (Get-Location) '_scratch/ui-check/app.err.txt'
$proc = Start-Process -FilePath 'dotnet' -ArgumentList @($dll, $Arguments) `
    -RedirectStandardOutput $out -RedirectStandardError $err -PassThru
try {
    $hwnd = [IntPtr]::Zero
    for ($i = 0; $i -lt ($WaitSeconds * 4); $i++) {
        Start-Sleep -Milliseconds 250
        $live = Get-Process -Id $proc.Id -ErrorAction SilentlyContinue
        if (-not $live) { break }
        if ($live.MainWindowHandle -ne [IntPtr]::Zero) { $hwnd = $live.MainWindowHandle; break }
    }

    if ($hwnd -eq [IntPtr]::Zero) {
        "window not found; stderr:"; Get-Content $err -ErrorAction SilentlyContinue | Select-Object -First 20
        throw 'window not found'
    }

    [void][Win]::ShowWindow($hwnd, 5)
    [void][Win]::SetForegroundWindow($hwnd)
    # HWND_TOPMOST + NOSIZE/NOMOVE: SetForegroundWindow alone often loses to whatever window had focus,
    # and a background window would be captured as "whatever is actually on screen".
    [void][Win]::SetWindowPos($hwnd, [IntPtr]::new(-1), 0, 0, 0, 0, 0x0053)
    Start-Sleep -Milliseconds 900
    if ([Win]::GetForegroundWindow() -ne $hwnd) {
        [void][Win]::SetForegroundWindow($hwnd)
        Start-Sleep -Milliseconds 600
    }
    if ([Win]::GetForegroundWindow() -ne $hwnd) { throw 'window is not foreground; refusing to capture another app' }

    $rect = New-Object Win+RECT
    [void][Win]::GetWindowRect($hwnd, [ref]$rect)

    if ($ClickAt) {
        Add-Type -AssemblyName System.Windows.Forms
        $parts = $ClickAt.Split(',')
        $cx = $rect.Left + [int]$parts[0]
        $cy = $rect.Top + [int]$parts[1]
        [void][Win]::SetCursorPos($cx, $cy)
        Start-Sleep -Milliseconds 300
        [Win]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)   # left down
        Start-Sleep -Milliseconds 80
        [Win]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)   # left up
        Start-Sleep -Milliseconds 700
        if ($Keys) { [System.Windows.Forms.SendKeys]::SendWait($Keys); Start-Sleep -Milliseconds 1200 }
    }
    $width = $rect.Right - $rect.Left
    $height = $rect.Bottom - $rect.Top
    if ($width -le 0) { throw 'bad window rect' }

    $bmp = New-Object System.Drawing.Bitmap $width, $height
    $gfx = [System.Drawing.Graphics]::FromImage($bmp)
    $gfx.CopyFromScreen($rect.Left, $rect.Top, 0, 0, (New-Object System.Drawing.Size $width, $height))
    $gfx.Dispose()

    $resolved = [System.IO.Path]::GetFullPath((Join-Path (Get-Location) $OutPath))
    $dir = Split-Path -Parent $resolved
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $bmp.Save($resolved, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    "saved $resolved (${width}x${height})"
}
finally {
    try { [void][Win]::SetWindowPos((Get-Process -Id $proc.Id -ErrorAction SilentlyContinue).MainWindowHandle, [IntPtr]::new(-2), 0, 0, 0, 0, 0x0053) } catch { }
    try { $proc.Kill() } catch { }
}
