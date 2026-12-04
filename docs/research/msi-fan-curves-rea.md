# How MSI's software handles laptop fan curves

Static analysis on 2026-12-04. Nothing was run on hardware, no MSI executable was started and no WMI method was called. Everything below is described in our own words. The decompiled sources and downloads live in `.re/` (gitignored) and must never be committed.

## Sources

| What | Version | Where it came from |
|---|---|---|
| Base Module back-end `API_NB_Base Module.dll` (old) | 1.0.2201.2401 | installed on the GF63 with Dragon Center; ILSpy output in `.re/ilspy/API_NB_Base_Module.dll` |
| Base Module back-end `API_NB_Base Module.dll` (new) | 1.0.2611.1101 (Nov 2026) | inside MSI Center 2.0.76.0 → `MSI Center SDK.exe` → "MSI NBFoundation Service" 2.0.2611.1101 installer; ILSpy output in `.re/ilspy-msicenter/API_NB_Base_Module_new.dll` |
| MSI Center laptop UI `UC_NB_Base Module.dll` | from MSI Center 2.0.76.0 appx | `.re/ilspy-msicenter/UC_NB_Base_Module.dll` (C# plus the raw `.baml` UI files) |
| `MSIWMIACPI2.dll` | 1.0.2410.0101 (installed) and 1.0.2606.1501 (new) | `.re/ilspy/MSIWMIACPI2.dll`, `.re/ilspy-msicenter/MSIWMIACPI2_new.dll` |
| `MSIAPService.exe` | 1.1.2408.1501 (installed) and 1.1.2611.1101 (new) | `.re/ilspy/MSIAPService.exe`, `.re/ilspy-msicenter/MSIAPService_new.exe` |
| System Monitor, Sendevsvc, AI Engine, User Scenario stubs | various | `.re/ilspy*/` |
| ACPI: GF63 Thin 10SC (WMI v1) | | `.re/acpi/DSDT.dsl` |
| ACPI: GS66 Stealth 10SE (WMI v1), Thin 15 B12UCX (WMI v2) | | testers' `dsdt.aml`, disassembled with our `iasl` into a scratch folder |
| Live data: GP66 Leopard 11UH (WMI v2), Thin 15 B12UCX (WMI v2) | Wyvern 0.5.7 reports | `reports/` (gitignored) |
| Registry on the GF63 | | `HKLM\SOFTWARE\WOW6432Node\MSI\One Dragon Center\Component\Base Module\Scenario` |
| Community cross-check | | YAMDCC "MSI EC Research" (codeberg) |

**How the new MSI Center was obtained.** The official `download.msi.com/uti_exe/desktop/MSI-Center.zip` (redirects to `download-2.msi.com`, 595 MB, 2026-11-23) holds an Inno Setup installer. Its single solid LZMA chunk holds an `.appxbundle` (the UI). The laptop back-end modules sit in `DCv2/Package/MSI Center SDK.exe`, a second Inno installer whose chunks are separate files. Inno stores `.exe`/`.dll` files with its x86 call-address filter applied. We re-implemented the decoder in Python and checked it byte-for-byte against three DLLs that also ship unfiltered in the appx (`CS_CommonAPI.dll`, `NB_Support.dll`, `Newtonsoft.Json.dll`). The nested "MSI NBFoundation Service" installer carries the current `API_NB_Base Module.dll`. MSI Center itself does not include it; it downloads it at run time.

## The data path in one picture

1. **UI** (`UC_AdvanceFan_Window` and three similar windows) shows 12 sliders: CPU 1–6 and GPU 1–6. Each slider sits horizontally at a temperature taken from the registry value `Default_Temp`, so the temperatures are display-only. On Save the UI sends a JSON string of 12 numbers separated by `;` (command `0x00 0x15`).
2. **Base Module** (`UserScenario.SetAdvanced_Data`) stores the string unchanged in `User_Fan` or `High_Fan`, then calls `setFan(1)` → `fan_UserOrDefault` → `Adv_Fan` (CPU, then GPU) → the EC.
3. **Defaults**: `Check_Fan` reads the EC's current curve once per EC firmware string (or when asked to re-check) and stores it as `Default_Temp`, `Default_Fan`, `User_Fan` and `High_Fan`. Choosing "Auto" writes `Default_Fan` back to the EC and then clears the custom-mode bit.

---

## Q1. Range of fan curve values

**Verdict: CONFIRMED. 0–150 on every model, with no per-model maximum anywhere.**

- **UI limit.** Every fan editor in MSI Center's laptop UI has 12 sliders, all fixed in the UI file at **Maximum = 150**. The four editors are `uc_advancefan_window`, `uc_p_advancefan_window`, `oc_optionintelligent_window` and `oc_optionintelligentprc_window`. The sliders have no Minimum (the WPF default is 0), step 1, and snap to whole numbers. We counted 12 "150" maximums in each of the four `.baml` files.
- **No model overrides it.** No code changes a fan slider's maximum. The only sliders whose maximum comes from the registry or a model check are the GPU overclock and PL1/PL2 sliders (`GPU_Core_Maximum`, `GPU_VRAM_Maximum` in `OC_Option*_Window`). The `"150"` that `UserScenario.Check_CPU_OC` writes to the registry is a GPU-overclock limit, not a fan limit.
- **The back-end never validates.** `Adv_Fan`, old and new, casts each value straight to a byte: no clamp, no scaling, no check. `fan_UserOrDefault` only checks how many fields the string has.
- **The firmware never validates.** The SCM0 write methods (`WSAF`/`WSAG`, GF63 and GS66 DSDTs) store the argument directly in the EC field. The WMI v2 `Set_Fan` handler (`WMAM` method 0x12, Thin 15 DSDT) copies the 8 payload bytes to the EC unchanged. `MSIAPService`'s generic `Set_Fan` pipe command (old and new) only converts text to bytes.
- **The only per-model fan table is a fan count.** `Fan.txt` (in `MSI NBFoundation Service`, 475 models), written to the registry value `GeneralSetting\Fan` by the NBFoundation setup (`MainWindow.RecordFanSpeedAndLEDToRegistry`), lists 1, 3 or 4 fans; 2 is the default. The GF63 Thin, Thin, Modern, Prestige and Summit families are listed as 1 fan. The newer editors (`OC_OptionIntelligent*`) **hide the GPU sliders when the count is 1**. The back-end still writes the GPU curve, using whatever values are stored. The count also decides whether System Monitor shows fan 3/4 RPM. It sets no maximum.
- **What the numbers mean depends on the model.** This is not code, but it matters:
  - GF63 Thin 11SC (YAMDCC): values above 100 have no visible effect.
  - GP66 Leopard 11UH (tester report): a flat curve of 100 gave 3994 RPM against 7272 RPM with Cooler Boost (about 55 %). There, 100 is not full speed.
  - So 150 is MSI's universal *cap*, not a universal scale.
- **On the GF63 itself:** the registry's `User_Fan` = `38;92;115;128;142;150;38;76;108;121;126;137`, saved by MSI's UI, already contains 150.

## Q2. How many speed points MSI writes

**Verdict: CONFIRMED that MSI only *chooses* 6 points per fan. The details differ between the two interfaces.**

What the EC holds, confirmed in both DSDT generations and in the GP66 EC dump:

| Fan | Up thresholds | Speed points | Down offsets |
|---|---|---|---|
| CPU | `0x69`–`0x70` (`0x69` = 0 °C, `0x70` = 100 °C) | `0x72`–`0x79` | `0x7A`–`0x7F` |
| GPU | `0x81`–`0x88` | `0x8A`–`0x91` | `0x92`–`0x97` |

The 7 adjustable speed points are `0x72`–`0x78` and `0x8A`–`0x90`.

**WMI v1 (SCM0).**
- `Adv_Fan` writes only `MSI_CPU`/`MSI_VGA` indices 11–16, which is EC `0x72`–`0x77` and `0x8A`–`0x8F`.
- Index 17 (`0x78`/`0x90`) and index 18 (`0x79`) are never written.
- Indices 4–10 (temperatures) and index 2 (`0x71`) are never written.

**WMI v2 (`MSI_ACPI`).**
- `Adv_Fan` reads `Get_Fan(1|2)` (8 bytes), overwrites bytes 1–6, and sends **all 8 bytes back** with `Set_Fan`.
- The Thin 15 DSDT shows `Set_Fan(1)` writes payload bytes 0–7 to `0x71`–`0x78`, and `Set_Fan(2)` writes them to `0x89`–`0x90`. So MSI does rewrite the 7th point (`0x78`/`0x90`) and the live byte (`0x71`/`0x89`) on every save, **but always with the value it just read**. The 7th point is never *set* by MSI.
- **New Base Module bug.** In 1.0.2611.1101, if the `Get_Fan` read fails, `Adv_Fan` logs it and still calls `Set_Fan` with whatever buffer came back. That can write zeros over `0x71`–`0x78`. The old module (1.0.2201) returned without writing. Wyvern must not copy this.

**Temperatures.**
- No MSI module calls `Set_Temperature` or `Set_Thermal`. We searched all decompiled modules, both Base Module versions, System Monitor, AI Engine and User Scenario.
- Only `MSIAPService`'s generic pipe command exposes them (`NativeNamedPipeClient.Set_Temperature`), and nothing we have calls it.
- The UI cannot edit temperatures.

**Which temperatures MSI reads.** MSI reads the same five thresholds on both interfaces:

| Interface | What MSI reads | EC bytes |
|---|---|---|
| v1 | `MSI_CPU[4..9]` | `0x69`–`0x6E` |
| v2 | `Get_Temperature(1)` bytes 0 and 3–7 | `0x69`, `0x6A`–`0x6E` |

The v2 `Get_Temperature(1)` layout is byte 0 = `0x69`, 1 = `0x6F`, 2 = `0x70`, 3–7 = `0x6A`–`0x6E` (Thin 15 DSDT, checked against the GP66 dump).

**What this means in practice.**
- MSI never shows or uses the 6th up-threshold (`0x6F`/`0x87`), so the band above it keeps the firmware's 7th point.
- GP66 example:
  - The firmware curve is CPU 0, 40, 48, 56, 64, 74, **84**, with the 7th point applying from 80 °C (`0x6F` = 0x50).
  - After an MSI "custom" save, the band from 80 °C up still runs at 84.

## Q3. Custom-curve fan mode byte

**Verdict: CONFIRMED for the old Base Module, CONTRADICTED for MSI's current one on WMI v2. No model-dependent branch in either.**

| Base Module | WMI v1 (`MSI_System[9]` = EC `0xF4`) custom | v1 auto | WMI v2 (EC `0xD4` via `Get_AP(1)[0]` → `Set_Data(0xD4)`) custom | v2 auto |
|---|---|---|---|---|
| 1.0.2201.2401 (installed on GF63) | set bit 7, clear bit 6 → `0x8D` | clear bits 7 and 6 | **set bit 6, clear bit 7 → `0x4D`** | clear bits 7 and 6 |
| 1.0.2611.1101 (MSI Center 2.0.76, current) | set bit 7, bit 6 untouched → `0x8D` | clear bits 7 and 6 | **set bit 7, bit 6 untouched → `0x8D`** | **clear bit 7 only** |

- The only branch in either version is `WmiMajorVersion >= 2`. There are no model, BIOS or EC checks in `Adv_Fan`/`Auto_Fan`.
- **What testers saw.** Both WMI v2 testers, Thin 15 B12UCX and GP66 Leopard 11UH, showed **`0x4D` works**: fans sped up and the byte read back `0x4D`. msi-ec also uses `0x8D` on its G2 layouts. Both encodings are therefore "custom" on at least some WMI v2 firmware.
- **The trap.** MSI's current "auto" clears only bit 7. A `0x4D` left behind by Wyvern or old Dragon Center stays custom after MSI Center switches to auto.
- **Silent mode** sets bit 4 of `0xF4`/`0xD4` (→ `0x1D`) in both versions. It is set when the Silent scenario (index 3) is chosen, at start-up and on resume, and cleared when leaving it.

## Q4. Does the MSI level / shift mode or a scenario cap fan speed?

**Verdict: NOT FOUND in MSI's software. Any cap is firmware behaviour.**

- `Shift` (both versions) only computes and writes `0xF2`/`0xD2`. It touches no fan register.
  - Values: `0xC0` + {Comfort 0, Green 1, ECO 2, User 3, Sport 4}.
  - The new version adds PowerSurge `0xC5` and Manual `0xC6`.
- Scenarios pair a shift value with a fan choice per scenario (registry `N_Scenario\Performance` and `\Fan`). The fan choice is 0 = auto (restore `Default_Fan`, then clear the custom bit), 1 = custom (`High_Fan` or `User_Fan`), 2 = Cooler Boost, and, new, 3 = the `Menu_Fan` curve. **Nothing scales or limits curve values by shift mode.**
  - Super Battery forces fan 0 with shift ECO (`0xC2`).
  - On the GF63, "Extreme Performance" lowering the curve (`gf63-thin-10sc.md` §2) is MSI writing its `Default_Fan` snapshot back, not the EC.
- **Firmware-side reports only** (not provable from MSI code): YAMDCC reports `0xC1` caps the fan around 60 % on a GF63 Thin 11SC, and `0xC2` disturbs custom curves. The GP66 test found no difference between `0xC1` and `0xC2`.
- **Cooler Boost** is EC `0x98` bit 7. v2 reads it via `Get_Thermal(3)` byte 0 and writes it with `Set_Data(0x98)`.
  - MSI clears Cooler Boost every time it applies auto or custom.
  - Turning Cooler Boost on writes only that bit and leaves the curve and mode byte alone.
  - New: `CoolerBoost_Not` switches it off by applying auto (`setFan(0)`).
  - On the GP66 it overrides the curve fully: 7272 RPM, against 3994 RPM with a flat 100.

## Q5. The live fan value and RPM

**`0x71`/`0x89`: CONFIRMED as the curve value in use.**

- **Mapping:** SCM0 `MSI_CPU[2]`/`MSI_VGA[2]`, and v2 `Get_Fan(1|2)` byte 0. The Thin 15 DSDT reads `0x71` and `0x89` as byte 0.
- **Live readings:** the GP66 dump shows `0x71` = 0x40 (64). At 73 °C (`0x68`), the CPU is in the ≥ 70 °C band, whose point `0x76` is 64: an exact match. `0x89` = 0x3A (58) is one band above the GPU's 57 °C, as you'd expect from the down-threshold hysteresis.
- **MSI never displays it.** It only passes the byte back on `Set_Fan`.
- **It ignores Cooler Boost.** The GP66 report read 74 at full Cooler Boost speed, so the value follows the curve, not the real duty.

**RPM: CONFIRMED identical math.** MSI's formula, 60 000 000 / (raw × 2 × 62.5), reduces exactly to **480 000 / raw**. The same expression appears in `UserScenario.CalculateFanSpeed` (old and new), System Monitor `PerformanceMonitor.GetFanSpeed` and Sendevsvc. YAMDCC's 478 000 is a community approximation.

Byte order and addresses:

| Interface | CPU fan | GPU fan | Fans 3 / 4 |
|---|---|---|---|
| v1 | high = `MSI_AP[3]`, low = `MSI_AP[2]` (`MSI_AP[n]` = EC `0xCF − n`, so EC `0xCC`/`0xCD`, big-endian) | high = `MSI_AP[5]`, low = `[4]` (EC `0xCA`/`0xCB`) | |
| v2 | `Get_Fan(0)` bytes 0–1 = EC `0xC8`/`0xC9` (big-endian) | bytes 2–3 = `0xCA`/`0xCB` | bytes 4–7 = `0xCC`–`0xCF`, read only when the fan count is above 2 |

The GP66 raw values `0x00B3`/`0x0089` give 2681 and 3503 RPM.

A raw value of 0 means "stopped / N/A". MSI's v1 System Monitor also replaces the GPU reading with the CPU one when it is above 12 000 RPM (a glitch filter).

## Q6. What could make "0–150 everywhere, write all 7 points, 0x8D old / 0x4D new" wrong

1. **"0x4D new" no longer matches MSI.** The current Base Module writes `0x8D` on WMI v2, and its auto leaves bit 6 alone. Tester hardware accepts `0x4D`, so `0x4D` works, but don't call it "MSI's rule".
   - Keep the measured per-firmware check (both candidates).
   - **Clear bits 6 and 7** whenever returning to auto, on every generation.
2. **Writing the 7th point goes beyond what MSI does.**
   - MSI leaves `0x78`/`0x90` at the firmware value.
   - It is safe to write: the same payload byte MSI already sends, and the EC accepts any byte.
   - It changes the hottest band (≥ `0x6F`), which MSI users never control.
   - If Wyvern exposes 7 points, it must save the firmware value first and restore it.
   - If Wyvern keeps MSI parity (6 points), "Max Cooling" via curves will not cover temperatures above `0x6F`. The 7th point is often lower than a 150 setting (84 on the GP66).
3. **The scale differs between models.** 150 is a safe universal cap because MSI itself sends it to every model. Its meaning varies: no effect above 100 on a GF63 11SC; on a GP66, 100 is about 55 % of the maximum. Don't label curve values as "%".
4. **Never send `Set_Fan` without a successful `Get_Fan` read first.**
   - The payload rewrites `0x71`–`0x78` (`0x89`–`0x90`) in full.
   - Send back the freshly read bytes 0 and 7.
   - Abort on a failed read. MSI's newest module skips this and can write zeros.
5. **WMI v3 exists.**
   - `MSIWMIACPI2` 1.0.2606 handles `Get_WMI` major = 3 with its own tables:
     - `Get_Fan`, `Set_Fan`, `Get_AP` and `Get_Temperature` accept only block index 0.
     - `Get_Thermal`, `Get_BIOS` and `Get_SMBUS` become 80-byte `*_64` calls.
   - MSI's Base Module still asks for `Get_Fan(1/2)` and `Get_AP(1)`. On a v3 laptop those calls fail inside the library, and its "custom" path would then write `0x00` to `0xD4`.
   - Wyvern should treat major ≥ 3 as unknown: no curve writes and no WMI v2 assumptions until a v3 report arrives.
   - The new library also adds a 4th `Get_Fan` block (index 3) and a 4th `Get_AP` block to the v2 tables. Nothing we have reads them, and the Thin 15 firmware only implements blocks 0–2.
6. **Fan count.**
   - On models `Fan.txt` lists with 1 fan (GF63 Thin, Thin, Modern, …), MSI hides the GPU curve. The GPU curve registers still exist and MSI still writes them.
   - 3- and 4-fan models (GS66, GT76, …) still have only two curves in every interface we saw.
7. **Auto relies on a snapshot.**
   - MSI's "auto" writes back the curve it captured when the EC firmware string changed.
   - If MSI Center first runs while a Wyvern curve is in the EC, MSI will treat Wyvern's curve as the default.
   - Wyvern should also snapshot the firmware curve per EC firmware, and restore it before leaving custom mode and on exit.
8. **Other EC fan bytes to leave alone:** `0x5B` (the new "fan health / dust" self-test sets bit 5 and reads bits 0–4, `FanSmartTest`) and the down-threshold offsets `0x7A`–`0x7F`/`0x92`–`0x97` (MSI never writes them).

## Consequences for Wyvern

- **Range:**
  - Keep the 0–150 whitelist on every model; it is exactly MSI's limit.
  - Validate whole numbers in 0–150 before any write. Neither MSI's software nor the firmware checks anything.
  - Show raw values, not percentages.
- **Points:**
  - The default should match MSI: write points 1–6.
  - If a 7th point is offered, make it an explicit extra:
    - snapshot `0x78`/`0x90` per EC firmware;
    - restore it on auto and on exit;
    - show its threshold (`0x6F`/`0x87`, v2 `Get_Temperature(1)` byte 1) so the user knows which band it controls.
  - Don't write temperatures (MSI never does).
- **WMI v2 write recipe:**
  1. `Get_Fan(n)`, and stop if it fails.
  2. Replace bytes 1–6 (or 1–7).
  3. Leave byte 0 as read.
  4. Send all 8 bytes with `Set_Fan(n)`.
  5. Read back to verify.
- **Mode byte:**
  - WMI v1 custom = set bit 7, clear bit 6 (`0x8D` on the GF63). Both MSI versions agree.
  - WMI v2: keep the measured choice between `0x4D` and `0x8D`. Try the firmware's current encoding first, then `0x8D` (MSI's current code and msi-ec), then `0x4D` (old MSI, proven on two testers).
  - Auto = clear bits 6 and 7 on both generations, so a stray `0x4D` can't survive.
  - Preserve the other bits (silent bit 4, low bits).
- **Cooler Boost:** keep it separate from curves. Clear it when applying custom or auto, as MSI does.
- **Live value:** label `0x71`/`0x89` as "curve target", not real fan speed. Use the tachometer for real speed.
- **RPM:** 480 000 / raw is MSI's exact constant.
  - v1: high byte = `MSI_AP[3]`/`[5]`, low byte = `[2]`/`[4]`.
  - v2: `Get_Fan(0)` bytes 0/1 (CPU), 2/3 (GPU), and 4–7 for fans 3–4.
- **Model handling:**
  - No per-model table is needed for the range or the mode byte.
  - A 1-fan list (or the user's choice) only decides whether to show a GPU curve.
  - Treat WMI major ≥ 3 as unsupported for curves until a report arrives.
- **Docs to update:** `wmi2-msi-acpi.md` §3 and §5.1 say "MSI Center sets bit 6 and clears bit 7 (`0x4D`)". That is true only for the 2022 Base Module. MSI Center's 2026 module uses bit 7.
