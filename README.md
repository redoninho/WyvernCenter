<p align="center"><img src="docs/icon.png" width="128" alt="Wyvern Center"></p>

# Wyvern Center

<p align="center">
  <a href="https://buymeacoffee.com/noptic"><img src="https://img.shields.io/badge/Buy_me_a_coffee-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black" alt="Buy me a coffee"></a>
  <a href="https://www.patreon.com/Noptic"><img src="https://img.shields.io/badge/Patreon-F96854?style=for-the-badge&logo=patreon&logoColor=white" alt="Patreon"></a>
</p>

A small, fast replacement for MSI Center on MSI laptops, in the spirit of [G-Helper](https://github.com/seerge/g-helper).
It lives in the tray, uses about 20 MB of RAM in the background, and installs no drivers or services.

> **Not affiliated with MSI.** "MSI" is a trademark of Micro-Star International. This is an independent, community
> project that talks to the laptop's firmware through interfaces already present in Windows.

## Screenshots

<p align="center">
  <img src="docs/screenshots/wyvern-main.png" width="300" alt="Main window: pick a profile">
</p>
<p align="center">
  <img src="docs/screenshots/wyvern-monitor.png" width="430" alt="Monitor: live temperatures, power, clocks and fans">
  &nbsp;
  <img src="docs/screenshots/wyvern-settings.png" width="235" alt="Settings: overlay, hotkeys, startup and this laptop">
</p>
<p align="center">
  <img src="docs/screenshots/wyvern-edit-profile-cpu.png" width="360" alt="Edit a profile: CPU cap, turbo and fan curve">
  &nbsp;
  <img src="docs/screenshots/wyvern-edit-profile-gpu.png" width="360" alt="Edit a profile: GPU clock, power and fan curve">
</p>

## What it does

- **Profiles:** one click sets everything:
  - CPU clock cap and turbo behaviour;
  - MSI's firmware power level;
  - the Windows power mode;
  - both fan curves;
  - the NVIDIA GPU's clock cap and power limit.

  It ships with five presets (Battery, Quiet, Balanced, Performance, Extreme), and you can add up to two of your own.
  Presets scale to your CPU and GPU: clock caps are fractions of your CPU's base and top speed and your GPU's top
  clock, power caps a fraction of your GPU's limit, and fan curves are percentages.
- **Profile hotkey** (Ctrl + Alt + P by default): cycles through profiles, with a small popup. Works from any app,
  even in a game.
- **Fan curves:** drag the six points per fan, with a live marker showing where each fan is now.
- **Thermal failsafe:**
  - at 95 °C, both fans go to full speed;
  - your settings come back at 85 °C.

  On models in experimental mode, fan curves can't be set yet: the failsafe only moves Silent fan mode to the
  firmware's Auto mode.
- **In-game overlay** (Ctrl + Alt + O):
  - FPS with 1% low and frame time, plus a graph of the last minute;
  - CPU and GPU clock, load, watts, temperature and fan RPM;
  - power draw broken down by part;
  - RAM and battery.

  Each line can be switched on or off. You can adjust its opacity and corner, and clicks pass through it.
- **Monitor:** where the watts go (CPU, RAM, GPU, screen, keyboard, fans, other), and two-minute graphs of every reading.
- **Max Cooling:** all fans to full speed, like MSI's Cooler Boost, done through the firmware fan curves. Turning it
  off puts your fans back.
- **Other controls:** keyboard backlight and screen refresh rate (automatic on charger and battery).
- **Set up this laptop / Verify my laptop** (the main window on a laptop without a profile, or Settings → This laptop):
  a guided check. Wyvern shows what it reads, you press a few keys, then it tries each setting for a few seconds and
  puts it back. On newer laptops it also measures the two things fan curves depend on (which setting switches custom
  curves on, and whether the laptop counts fan speed to 100 or 150) by watching the fan's RPM. When it finishes, a
  laptop without a profile can switch control on with its own measured values.
- **Support report** (the wizard's last page, or Settings → This laptop → Send support report): the model, firmware
  version and firmware readings; no serial numbers or personal data. Wyvern Center sends nothing itself. The window
  opens a new email to info@noptic.net in Gmail, Outlook.com or your email app (the report is already copied: paste
  and send), or gives you the address, the text and the two files to send by hand, or the GitHub form.
- **Restore:** every original value is saved before Wyvern Center first changes it, and *Restore original settings* puts
  them all back.

## Supported laptops

| Laptop | EC firmware | Status |
|---|---|---|
| MSI GF63 Thin 10SC | `16R5EMS1.102` | Supported |
| MSI GS66 Stealth 10S | `16V1EMS1.111` | Supported (fan curves read-only) |
| MSI Thin 15 B12UCX | `16R8IMS2.116` | Supported (first 11th-gen-and-later model; battery limit without MSI software) |

Other MSI laptops start in **read-only mode**: temperatures and fans are shown, nothing is written.
**Settings → This laptop** then offers two things:

- **Allow changes (experimental):**
  - Same board, different firmware version: uses that model's profile.
  - Any other MSI laptop: uses the generic profile. It covers performance mode, fan mode, keyboard backlight and (with
    MSI's Dragon Center service switched on) the battery limit, using MSI's standard encoding. Before each write it checks
    that the current value looks like that setting, and refuses if not. It never changes fan curves, because their scale
    differs between models.
  - Newer laptops (11th gen and later): the generic profile covers performance level, keyboard backlight, Max Cooling
    (the firmware's Cooler Boost) and the battery limit, all straight through the firmware. Fan mode and fan curves need
    a profile for the model.

    Turning experimental mode off restores the original values first.
- **Create support report:** saves your laptop's firmware details (`report.md` and `dsdt.aml` in
  `C:\Program Files\Wyvern Center\data\reports\<model date>`). Attach them to a
  ["Support my laptop" issue](.github/ISSUE_TEMPLATE/new-model.yml), or email them to info@noptic.net, so the model can
  be added properly. See [docs/adding-a-model.md](docs/adding-a-model.md).

Non-MSI laptops aren't supported.

## Install

1. Download `WyvernCenter-<version>-folder.zip` from [noptic.net/software](https://noptic.net/software) or the
   [Releases page](../../releases) and unzip it. Every release is built from this repository by GitHub Actions, with a
   SHA-256 checksum and a build attestation (`gh attestation verify WyvernCenter-<version>-folder.zip -R redoninho/WyvernCenter`).
   The exe isn't code-signed yet, so SmartScreen asks first: **More info → Run anyway**.
   (`WyvernCenter-<version>.zip`, the single exe, is only there so copies older than 0.6 can update.)
2. Run `WyvernCenter.exe` from the unzipped folder and accept the administrator prompt; firmware access needs admin rights.
   It copies itself to `C:\Program Files\Wyvern Center\app-<version>` (every file checked against its file list) and
   carries on from there, so nothing it loads later comes from a folder other programs can write to. The unzipped
   folder can be deleted afterwards.
3. Optional: **Settings → Startup** starts it at logon, without a UAC prompt. `C:\Program Files\Wyvern Center\WyvernCenter.exe` is a small launcher that starts the
   newest installed version: pin or shortcut that one, it stays put across updates. It is native code and removes the
   per-user .NET runtime settings (profiler DLLs, start-up hooks) before starting Wyvern Center, so the elevated copy
   started at logon can't be made to load a DLL another program chose.

Why a folder, not one exe (from 0.6): the .NET runtime files keep Microsoft's own signatures, which Microsoft Defender
trusts. Packed into a single exe they lost them, so Defender scanned all ~147 MB at every start and Wyvern was slow to
open. Only Wyvern's own few files (under 1 MB) are unknown to Defender now.

**Updates** (from 0.5.4): Wyvern Center asks GitHub for the latest release at start-up and once a day (only its version
number is sent; switch it off in **Settings → Updates**). When a newer one is out, the tray says so and **Update** downloads
it from this repository's Releases, checks the zip against the release's SHA-256 checksum and every file in it against the
file list the maintainer signed (from 0.6; before, the single exe was signed from 0.5.5), puts it in its own folder in
`C:\Program Files\Wyvern Center` next to the running copy, moves the startup task to it and restarts; the older folder is
removed at the next start. Nothing installs without
that click. The signature is made offline with a key that never goes to GitHub (`tools/sign-release.ps1`, public key in
`UpdateSignature.cs`), so a release someone else managed to publish here would not be installed.

Requirements: Windows 10 or 11 (64-bit). The .NET runtime is included in the folder.

Dragon Center and MSI Center can override fan and performance settings. The footer shows whether their services are
active; hover it to see which ones to set to Disabled. Wyvern Center never changes services itself.

## How it works

| What | How |
|---|---|
| Fans, performance mode, keyboard, sensors | The firmware's `SCM0` WMI data blocks (`MSI_System`, `MSI_CPU`, …), which map one-to-one onto EC registers. Read through MSI's `root\WMI` classes, or by firmware GUID when those aren't installed. No driver and no MSI software needed. |
| Newer laptops (11th gen and later) | The firmware's WMI v2 interface (`MSI_ACPI`), called by GUID. Full control on models with a profile; the basics elsewhere with the experimental option. |
| Battery charge limit (10th gen and older) | Not exposed by the firmware, so it goes through MSI's own Dragon Center service (`MSI Foundation Service`), the way Dragon Center sets it. Opt-in (Settings → This laptop), off by default. Wyvern starts the service only for the change, stops it about 10 s later and sets it back to Disabled if it was. Wyvern remembers the limit and puts it back at start-up if the laptop lost it. MSI's firmware only starts charging again 10 % below the limit, so when you plug in a few percent under it Wyvern raises the limit briefly and puts it back once the battery gets there (also before shutdown and sleep). Note that this MSI service has known security issues (CVE-2026-37452/-37453/-37454) while it runs. |
| Max Cooling | Wyvern's Cooler Boost: both fan curves to full speed through the firmware, put back when turned off. |
| CPU clock and turbo | Windows power plan settings (`PROCFREQMAX`, `PERFBOOSTMODE`, …) and the Windows power mode. |
| GPU clock cap and power limit | NVIDIA NVML clock locks. The power limit is a software limiter that steps the clock cap. |
| FPS | A real-time ETW session on DXGI and Direct3D 9 present events. |

Safety rules the code follows:

- every setting is on a per-model whitelist with allowed values;
- every write is read back;
- the original values are snapshotted before the first write;
- a setting that fails once is not retried that session;
- the thermal failsafe runs on its own thread.

See [docs/research/gf63-thin-10sc.md](docs/research/gf63-thin-10sc.md) for how the firmware interface was mapped.

## Build

Needs the .NET 8 SDK on Windows.

```powershell
dotnet test                 # unit tests (no hardware needed)
.\publish.ps1               # self-contained folder build + signed-off file list -> dist\WyvernCenter.\publish.ps1 -Legacy       # also the old single-file exe -> dist\legacy\ (releases ship it for 0.5.x updaters)
```

A development build (`dotnet run --project src/WyvernCenter`) works, but it can't be installed for startup: an elevated logon
task must never run files from a user-writable folder.

Layout:
- `src/WyvernCenter.Core`: hardware access, safety, profiles and features (no UI).
- `src/WyvernCenter`: the WinForms tray app.
- `tests/`: unit tests.
- `tools/MsiProbe`: a read-only diagnostics tool used to map new models.

## Contributing

Contributions are welcome, especially new model profiles. See [CONTRIBUTING.md](CONTRIBUTING.md). Report security
issues privately: see [SECURITY.md](SECURITY.md).

## Support

Wyvern Center is free, has no ads or accounts and stays that way. If it helped you, you can support it here:

[![Buy me a coffee](https://img.shields.io/badge/Buy_me_a_coffee-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/noptic)
[![Patreon](https://img.shields.io/badge/Patreon-F96854?style=for-the-badge&logo=patreon&logoColor=white)](https://www.patreon.com/Noptic)

## License

[GPL-3.0](LICENSE).
