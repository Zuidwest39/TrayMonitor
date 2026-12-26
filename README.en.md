# TrayMonitor

[Русская версия](README.md) · English version

A compact Windows notification-area utility that shows **CPU and GPU load and temperature**, plus
**system RAM and dedicated video memory (VRAM) usage**.

CPU temperature comes **only from PawnIO** through official modules for Intel and AMD. Without PawnIO or
administrator rights it is shown as `—`; all other metrics keep working. TrayMonitor does not install drivers
itself — PawnIO is installed once by the separate `install-pawnio.ps1` script with a normal UAC prompt.
When PawnIO is installed, the app requests elevation (UAC) on manual launch; autostart is a Task Scheduler
logon task with highest privileges, so it starts without a UAC prompt.

## Features

- **Compact panel** (280×186 px at 100 % scale): two cards — Processor and Graphics card: temperature,
  device name, load bar with percentage and a **label-less memory bar** below it. The **ⓘ** button opens the
  “About sensors” page (280×338 px).
- **Bar icons:** each bar has its own vector icon in the metric color: blue CPU chip, green RAM module,
  violet graphics card with fan, orange VRAM chip with 2×2 cells.
- **TempPanel:** the pin button in the header or **“TempPanel”** in the tray menu pins the panel and remembers
  its position. The panel can be dragged by its header/background to any place (including another monitor);
  the pinned position is saved between runs.
- **Always visible:** while the application is running, the panel never hides or collapses — not when clicking
  another window or the desktop, not on `Esc`, and not when clicking a tray icon (which only brings the panel
  to the front). If Windows/Explorer hides or minimizes the window (Show Desktop, RDP reconnect, etc.), the
  app automatically shows the panel again. The close button in the header and `Alt+F4` exit the whole app.
- **Opacity:** tray menu → **“Opacity”** — 100, 90, 80, 70, 60 or 50 %.
- **Always on top:** while enabled (`TopMost`), the panel stays above other windows. If disabled, it can be
  covered by other windows, but it keeps running and stays visible.
- **GPU fan speed:** compact capsule `1368 rpm` in the Graphics card header, right after the title.
  At zero RPM it shows **`no rotation`**; if the driver does not report RPM, no capsule is shown.
- **Fan-stopped email alert (optional, off by default):** when GPU fan RPM is 0, sends an email to the
  configured address via an SMTP server. Settings include recipient email, SMTP server, port, SSL/TLS, login
  and password; a **“Send test email”** button is available. The SMTP password is encrypted with Windows DPAPI,
  not stored in plain text. The alert is re-armed after the fan spins up and is rate-limited to one email per
  10 minutes. Network access is used only when alerts are enabled or a test email is sent.
- **Two tray icons by default:** blue — CPU temperature, violet — GPU temperature; update every second.
  They turn yellow at ≥ 70 °C and red at ≥ 85 °C; missing data is grey `--`.
  Tray modes: “CPU & GPU temperature (two icons)” (default), “Maximum temperature”, “CPU temperature”,
  “GPU temperature”, “CPU load”, “GPU load”.
- **Tray tooltip** shows temperature, load and device name.
- **Language:** Russian and English. Tray menu → **“Language” / “Язык”** → “System (Windows)”, “Русский” or
  “English”. Default is the Windows UI language (Russian for ru-*, otherwise English). Switching applies
  immediately without restart: menu, panel, “About sensors”, SMTP dialog and email texts.
- **Right-click menu:** open panel, tray mode, update interval (1 / 2 / 5 s), TempPanel, Always on top,
  Opacity, fan alert toggle, alert email settings, Start with Windows, Language, About sensors, Exit.
- **Autostart with Windows** (Task Scheduler task with PawnIO, or `HKCU\...\Run` without it).
- **Single instance:** a second launch asks the running instance to show its panel instead of adding icons.
- **Settings** are stored in `%APPDATA%\TrayMonitor\settings.json`.

## CPU temperature and PawnIO

Windows has no universal user-mode API for CPU core temperature: it lives in MSR (Intel), SMN/SMU (AMD)
and PCI configuration space, accessible only from kernel mode. TrayMonitor does not install anything;
the only source of CPU temperature is the separately installed **PawnIO** driver
([pawnio.eu](https://pawnio.eu), GPL-2.0, author namazso). TrayMonitor loads official signed modules from
PawnIO.Modules 0.2.12 (LGPL-2.1, shipped next to the exe in `PawnIo\` with `COPYING` and `NOTICE.txt`).
Only read operations are used:

| CPU | Module | What is read | Source label |
| --- | --- | --- | --- |
| Intel | `IntelMSR.bin` | MSR `0x1A2` (`TjMax`) and `0x19C` (valid bit and delta) per core; hottest core is shown | `PawnIO` |
| AMD Family 17h–1Ah (Zen / Zen+ / Zen 2–5: Ryzen 1000–9000, Threadripper, EPYC) | `AMDFamily17.bin` | SMN `0x00059800` (`THM_TCON_CUR_TMP`) via `ioctl_read_smn` | `PawnIO AMD SMN` |
| AMD Family 15h models 60h–7Fh | `AMDFamily10.bin` | SMU register `0xD8200CA4` via `ioctl_read_smu` | `PawnIO AMD SMU` |
| AMD Family 10h–16h (Phenom, Athlon II, FX, APU) except 15h 60h–7Fh | `AMDFamily10.bin` | PCI misc control `0xA4` via `ioctl_read_miscctl` | `PawnIO AMD MISC` |
| AMD Family 0Fh (Athlon 64 / X2, Opteron K8) | `AMDFamily0F.bin` | THERMTRIP status via `ioctl_get_thermtrip` | `PawnIO AMD THERMTRIP` |

- **Intel:** thread affinity is set per logical CPU; temperature = `TjMax − Delta`, hottest core wins.
- **AMD Zen:** `CurTmp = (reg >> 21) × 0.125 °C`; subtract 49 °C when RangeSel (`0x80000`) or
  `TjSel == 11b` is set. For models where AMD offsets Tctl above Tdie (Ryzen 1600X/1700X/1800X by 20 °C,
  Ryzen 2700X by 10 °C, Threadripper 19xx/29xx by 27 °C) Tdie is shown; otherwise Tctl = Tdie.
- **AMD Family 10h–16h:** SMU path for 15h 60h–7Fh; otherwise reported temperature register with 49 °C
  offset handling. `AMDFamily10.bin` also contains the frequency-measurement IOCTL
  `ioctl_measure_tsc_multiplier`, but TrayMonitor **never calls it**.
- **AMD Family 0Fh:** THERMTRIP for cores 0 and 1 with −49 °C offset (−28 °C for some 65 nm AM2+ models),
  hottest core wins.
- SMN/SMU/THERMTRIP reads take the shared `Global\Access_PCI` mutex (wait up to 0.5 s) to coexist with
  other monitoring tools.
- Unsupported CPUs or a missing module show `—`.

**Rights:** `\Device\PawnIO` is accessible only to SYSTEM and Administrators. When PawnIO is installed,
TrayMonitor restarts itself elevated via standard UAC on manual launch. If UAC is declined, it keeps running
without admin rights: CPU temperature shows `—`, everything else keeps updating. `--probe` and
`--set-autostart` run with the rights they were given.

Install PawnIO once (administrator rights needed): run
`powershell -ExecutionPolicy Bypass -File .\install-pawnio.ps1` in `dist` and confirm UAC. The script
downloads the official `PawnIO_setup.exe` 2.2.0 from GitHub, verifies SHA-256 and Authenticode
(`namazso.eu`) and installs it with `-install -silent`. TrayMonitor picks up the driver within 30 s.

### Testing on AMD

1. Copy the whole `dist` folder (with `AMDFamily*.bin` in `PawnIo\`).
2. Install/check PawnIO 2.2.0 with `install-pawnio.ps1` if not installed.
3. Open **PowerShell as administrator**, `cd` to `dist` and run:

   ```powershell
   Start-Process .\TrayMonitor.exe -ArgumentList '--probe','5','--out',"$env:TEMP\tm-probe.txt" -Wait
   Get-Content "$env:TEMP\tm-probe.txt"
   ```

   The CPU source should be `PawnIO AMD SMN` (Ryzen/Zen), `PawnIO AMD SMU`, `PawnIO AMD MISC` or
   `PawnIO AMD THERMTRIP` according to the family. Compare the value with HWiNFO /
   LibreHardwareMonitor / BIOS. If temperature is missing or wrong, provide the probe output, CPU model,
   Windows version and `%APPDATA%\TrayMonitor\settings.json`.

## Data sources

| Metric | Source | Notes |
| --- | --- | --- |
| CPU load | `GetSystemTimes` (Win32) | No performance counters, no third-party libraries. |
| System RAM | `GlobalMemoryStatusEx` (Win32) | Used = total physical RAM − available; green bar and percent in the Processor card. |
| GPU load | PDH `\GPU Engine(*)\Utilization Percentage` | English counter names (`PdhAddEnglishCounterW`); sum per engine across processes, max across engines. |
| VRAM | Total: `DXGI_ADAPTER_DESC1.DedicatedVideoMemory`; used: PDH `\GPU Adapter Memory(*)\Dedicated Usage` matched by adapter LUID | Orange bar and percent in the Graphics card. |
| GPU temperature, fan | `D3DKMTQueryAdapterInfo(KMTQAITYPE_ADAPTERPERFDATA)` | Standard WDDM 2.4+ interface (Windows 10 1709+). |
| GPU name | DXGI (`DXGI_ADAPTER_DESC1`) by LUID, fallback `EnumDisplayDevices` | Correct physical adapter even in RDP. |
| CPU name, family | Registry (`ProcessorNameString`) + CPUID | Vendor/family/model select the PawnIO module. |
| CPU temperature | PawnIO + official modules | Intel and AMD Family 0Fh, 10h–16h, 17h–1Ah; administrator rights required. |

In an RDP session DXGI may list both the physical GPU and a duplicate indirect-display adapter with the
same name and VRAM but a different LUID. TrayMonitor picks the LUID that owns the PDH `GPU Engine` /
`GPU Adapter Memory` instances and reopens D3DKMT by that LUID, so GPU load and VRAM stay accurate in RDP.

TrayMonitor does not install drivers/services or launch third-party processes. PawnIO is installed by
`install-pawnio.ps1` (UAC) and is not bundled into the exe. There are no third-party NuGet packages — only
the .NET BCL and Win32 APIs. Modules in `PawnIo\` are LGPL-2.1 (see `PawnIo\COPYING`, `PawnIo\NOTICE.txt`).

## Installation and running

`dist` contains a framework-dependent single-file exe (~0.36 MiB) requiring **.NET 10 Desktop Runtime
(x64)**. A self-contained build can be produced with `.\build.ps1 -SelfContained` (about 47 MB, no .NET
required).

```text
dist/
├─ TrayMonitor.exe          app (single-file, ~0.36 MiB; requires .NET 10 Desktop Runtime x64)
├─ install-pawnio.ps1       installs PawnIO 2.2.0 (UAC, SHA-256 and signature check)
├─ install-tray.ps1         installs to C:\Program Files\TrayMonitor and configures autostart (UAC)
└─ PawnIo/
   ├─ IntelMSR.bin          Intel MSR (DTS)
   ├─ AMDFamily17.bin       AMD Family 17h–1Ah (Zen, SMN)
   ├─ AMDFamily10.bin       AMD Family 10h–16h (PCI misc/SMU)
   ├─ AMDFamily0F.bin       AMD Family 0Fh (K8, THERMTRIP)
   ├─ COPYING               LGPL-2.1 license text
   └─ NOTICE.txt            versions, SHA-256 and module purpose
```

### Installing to Program Files (recommended)

To use TrayMonitor like a regular application and not depend on a `Documents` folder, install it into
`C:\Program Files\TrayMonitor`. In `dist` run:

```powershell
powershell -ExecutionPolicy Bypass -File .\install-tray.ps1
```

Confirm UAC. The script stops a running instance, copies `TrayMonitor.exe`, `PawnIo` and the scripts to
`C:\Program Files\TrayMonitor`, configures autostart for the current user pointing to the installed path
(Task Scheduler task with a 10-second logon delay and no 72-hour execution limit when PawnIO is installed;
`HKCU\...\Run` otherwise) and starts the installed app. After that the old `dist` folder can be deleted.
Portable runs directly from `dist` are also possible.

1. (For CPU temperature) Run `install-pawnio.ps1` and confirm UAC:
   `powershell -ExecutionPolicy Bypass -File .\install-pawnio.ps1`.
2. Run `TrayMonitor.exe` — the panel appears in the bottom-right corner above the taskbar and two icons
   appear in the tray (blue CPU, violet GPU). With PawnIO installed Windows shows a UAC prompt; if declined,
   CPU temperature shows `—` while other metrics work.
3. **Left-click a tray icon** — bring the panel to the front (the panel always stays visible).
4. **Right-click a tray icon** — settings menu and Exit.
5. **TempPanel:** click the pin button in the panel header or choose “TempPanel” in the menu to remember its
   position; drag the panel by its header/background. The panel never hides or collapses while the app is
   running; `Esc` on the About sensors page goes back. The close button in the header or **menu → Exit**
   terminates the whole application.
6. If only one of the two tray icons is visible, Windows auto-hides tray icons into the `^` overflow; drag the
   blue CPU icon out of `^` once (stable IDs: CPU = 1, GPU = 2) or enable “Always show all icons in the
   notification area” in Windows Settings.

### Tray menu

- **Open panel** — show the panel.
- **Tray icon** — tray metric; default is two icons: blue CPU and violet GPU temperature.
- **Update interval** — 1, 2 or 5 seconds.
- **TempPanel** — pin the panel and remember its position between runs; drag it by the header/background.
  The panel is always visible while the app is running.
- **Always on top** — panel stays above other windows (`TopMost`). If disabled, it can be covered by other
  windows, but never hides.
- **Opacity** — 100 %, 90 %, 80 %, 70 %, 60 % or 50 %.
- **Alert if the fan stops** — toggle email alerts when GPU fan RPM is 0. First enable opens SMTP settings
  if they are not configured yet.
- **Alert email…** — recipient email, SMTP server, port, SSL/TLS, login, password and “Send test email”.
- **Start with Windows** — Task Scheduler logon task (highest privileges, 10-second delay, no execution time
  limit) with PawnIO, or `HKCU\...\Run` without PawnIO.
- **Language** — System (Windows), Русский, English; applies immediately.
- **About sensors…** — sensor info page with current sources.
- **Exit** — quit cleanly and remove tray icons.

At autostart the panel opens and stays visible just like on a normal launch (the app runs in the tray).

### Setting up the email alert

1. Right-click a tray icon → **“Alert email…”**.
2. Enter **Recipient email**, **SMTP server**, port (usually `587`), enable **SSL/TLS**, and optionally SMTP
   login and password (use an app-specific password for providers with two-factor authentication).
3. Click **“Send test email”** to verify delivery, then **“Save”**.
4. Enable **“Alert if the fan stops”** in the menu — a checkmark appears.

The email is sent at `GpuFanRpm == 0`: subject “TrayMonitor: GPU fan stopped”, body contains graphics card
model, GPU temperature, time and computer name. After the fan spins up the alert is re-armed; repeated emails
are rate-limited to one per 10 minutes. Some GPUs stop their fan at idle (0-RPM mode), which will trigger
emails on each such transition — disable the option if not desired.

## Command line (diagnostics)

| Command | Purpose |
| --- | --- |
| `TrayMonitor.exe --autostart` | Silent start used by autostart. |
| `TrayMonitor.exe --exit` | Ask the running instance to exit cleanly (works without admin rights). |
| `TrayMonitor.exe --set-autostart on` / `off` | Enable/disable autostart without showing the panel (admin required with PawnIO). |
| `TrayMonitor.exe --probe 5` | Poll sensors for 5 seconds and print values. |
| `TrayMonitor.exe --probe 5 --out report.txt` | Same, write report to a file. |
| `.\install-pawnio.ps1` (from `dist`) | Install/check PawnIO 2.2.0 (UAC, hash and signature verification). |
| `.\install-tray.ps1` (from `dist`) | Install to `C:\Program Files\TrayMonitor`, configure autostart and start (UAC). |

Example `--probe` output (run as administrator, PawnIO 2.2.0):

```text
[12:00:00.000] CPU load=3.7% temp=33.0 C source=PawnIO | GPU load=7.3% temp=24.0 C fan=1369 rpm source=D3DKMT | RAM=26.3% VRAM=5.4%
[12:00:01.000] CPU load=13.4% temp=35.0 C source=PawnIO | GPU load=10.7% temp=24.0 C fan=1372 rpm source=D3DKMT | RAM=26.3% VRAM=5.4%
...
Summary:
  CPU: <processor model> | load 10.3% | temp 33.0 C (PawnIO)
  GPU: <graphics card model> | load 9.3% | temp 23.0 C (D3DKMT) | fan 1371 rpm
  RAM: <used> / <total> GiB used (26.3%)
  VRAM: <used> / <total> GiB used (5.4%)
```

On AMD Ryzen the CPU source looks like `source=PawnIO AMD SMN` (depending on the CPU family). A non-elevated
`--probe` shows `temp=n/a` (`source=none`), because `\Device\PawnIO` is not accessible without administrator
rights; other metrics still work.

## Settings

File `%APPDATA%\TrayMonitor\settings.json`:

```json
{
  "Version": 5,
  "TrayMetric": "BothTemperatures",
  "UpdateIntervalMs": 1000,
  "Pinned": false,
  "PanelOpacityPercent": 100,
  "PanelTopMost": true,
  "FanAlertEnabled": false,
  "FanAlertEmail": "",
  "SmtpHost": "",
  "SmtpPort": 587,
  "SmtpUseSsl": true,
  "SmtpUser": "",
  "SmtpPasswordProtected": "",
  "Language": "System"
}
```

- `TrayMetric`: `BothTemperatures` (default, two icons), `MaxTemperature`, `CpuTemperature`,
  `GpuTemperature`, `CpuLoad`, `GpuLoad`.
- `UpdateIntervalMs`: `1000`, `2000` or `5000`.
- `Pinned`: TempPanel mode (panel position is remembered between runs).
- `PanelOpacityPercent`: `100`, `90`, `80`, `70`, `60` or `50`.
- `PanelTopMost`: `true` — always on top; `false` — can be covered by other windows (the panel still never
  hides while the app is running).
- `PanelX`, `PanelY`: saved TempPanel position (written after dragging; omitted when default).
- `FanAlertEnabled`: enables the GPU fan-stopped email alert.
- `FanAlertEmail`: recipient address.
- `SmtpHost`, `SmtpPort`, `SmtpUseSsl`: SMTP server, port (default `587`) and STARTTLS/SSL.
- `SmtpUser`: SMTP login; if it is an email address it is also used as sender, otherwise `FanAlertEmail`
  is the sender.
- `SmtpPasswordProtected`: SMTP password encrypted with Windows DPAPI for the current user (never stored
  as plain text; edit via the dialog).
- `Language`: `System` (Windows UI language), `Russian` or `English`.
- `Version`: settings format version; old files without a version migrate the old default `MaxTemperature`
  to `BothTemperatures`.

The file can be edited manually while the app is closed; corrupted files fall back to defaults.

## Building from source

Requires Windows with [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
cd TrayMonitor
.\build.ps1                  # compact framework-dependent exe (~0.36 MiB) in dist
.\build.ps1 -SelfContained   # self-contained exe (~47 MB, no .NET required) in dist-selfcontained
```

Normal development build: `dotnet build -c Release`; run: `dotnet run -c Release`.

The main `dist\TrayMonitor.exe` is a framework-dependent single-file exe (exact sizes are listed in the
Russian README and change with each build); it uses the installed **.NET 10 Desktop Runtime (x64)**.
`PawnIo\*.bin` and scripts stay next to the exe and are not bundled. A self-contained build packs the whole
.NET runtime and WinForms, hence ~47 MB; `PublishTrimmed` is unsupported for WinForms (`NETSDK1175`), and
single-file compression is not available for framework-dependent builds (`NETSDK1176`).

## Limitations

- **CPU temperature** requires PawnIO and administrator rights. Supported: Intel and AMD Family 0Fh
  (K8), 10h–16h (Phenom/Athlon II/FX/APU) and 17h–1Ah (Zen/Zen+/Zen 2–5). Unsupported CPUs show `—`.
  No Core Temp, WMI or ACPI fallback is used.
- **AMD Family 0Fh/10h–16h** readings depend on model and firmware; some exotic boards or VMs may not
  expose the sensor.
- **PawnIO** is a third-party driver (GPL-2.0, https://pawnio.eu) installed separately with administrator
  rights; TrayMonitor never installs it automatically. Modules are LGPL-2.1, sources in
  `namazso/PawnIO.Modules`.
- **Primary display adapter** is used; there is no GPU selector for hybrid laptops.
- **GPU temperature via D3DKMT** requires a WDDM 2.4+ driver (Windows 10 1709+).
- **GPU load** is the busiest single engine (like Task Manager), not a sum over engines; at idle it can
  show `0%` while VRAM usage is non-zero.
- **RAM/VRAM bars:** CPU card shows used physical RAM; GPU card shows dedicated VRAM. If the
  `GPU Adapter Memory` counter is unavailable, the orange bar shows `…`.
- **Fan alert:** sent at `GpuFanRpm == 0`, including a start with an already stopped fan; re-armed after the
  fan spins up and rate-limited to one per 10 minutes. Background delivery errors are silent (use “Send test
  email”); SMTP uses STARTTLS (`EnableSsl`), implicit TLS on port 465 is not supported.
- TempPanel opacity/position are saved in `%APPDATA%\TrayMonitor\settings.json`; position is clamped to the
  current desktop on monitor/DPI changes.
- The executable is not code-signed, so SmartScreen may warn on first launch.
- Windows x64 only.

## Uninstall

1. Tray menu → **Exit**.
2. Disable **“Start with Windows”** if enabled; when deleting manually remove the scheduled task as
   administrator: `schtasks /Delete /TN TrayMonitor /F` (and the `TrayMonitor` value from
   `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` if present).
3. Delete the `TrayMonitor` folder (or `C:\Program Files\TrayMonitor` if installed) and
   `%APPDATA%\TrayMonitor`.
4. PawnIO can be removed separately in Windows Settings → Apps if no other app needs it.
