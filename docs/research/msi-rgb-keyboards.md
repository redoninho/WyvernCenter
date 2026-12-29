# MSI laptop RGB keyboards: what MSI Center sends over USB HID

Static reading only, 2026-12-29. Nothing was sent to a device.

Sources, from the MSI Center 2.0.76.0 package:

- `UC_Mystic%20Light.dll`, decompiled to `.re/ilspy-msicenter/UC_MysticLight/`. All `file:line` references are to that folder.
- `Mystic%20Light/MsiHid_x64.dll`, version with SHA-256 `6f24839d...3b56da5f`, read in Ghidra. Addresses are virtual addresses.

**Main gap.** MSI Center has a background lighting program, `LEDKeeper2.exe`. It is named in `DCv2.exe` and `CS_CommonAPI/C_Server.cs:80`, but it is not in this package: Mystic Light is a separately downloaded feature. MSI's public package list was fetched to look for it (`liveupdate-2.msi.com/autobios/msicenter/Release/PackageDataV2_NB.dat`), but the list is encrypted and was left alone. Installing Mystic Light from inside MSI Center would put the program on disk. For the newer keyboards (1604, 1606, 1608, 2633, 1801, 2654, 1605) the window hands the colour to that program through the registry, so the bytes the program really sends were not seen. Points that depend on it are marked **unverified**.

## 1. Bytes for steady colour and off

Every report is a 64-byte buffer, zero-filled, with the report ID in byte 0. After each SetFeature, MSI clears a 64-byte buffer, sets byte 0 to 01 and calls GetFeature. It never checks the result or the reply.

### Effect numbers

| Class | Off | Steady | Others | Evidence |
|---|---|---|---|---|
| 4Zone | 0 | 1 | Breath 2, ColorCycle 3, Wave 4 | `Class_4Zone.cs:79` |
| 24Zone, 25Zone, 26Zone | 0 | 1 | as above, plus Dance 5, Wheel 6, BouncyBall 7 | `Class_24Zone.cs:66`, `Class_25Zone.cs:69`, `Class_26Zone.cs:69` |
| PerKey | **6** | 1 | **Disco 0**, Breath 2, ColorCycle 3, Wave 4, Reactive 5, Ripple 7, Comet 8 | `Class_PerKey.cs:66` |

The numbers are not interchangeable. 0 on a PerKey keyboard is Disco, and 6 on a 24/25/26Zone keyboard is Wheel.

The `Enum_Button_LED_Style` and `Enum_ComboBox_LED_Style` enums are screen positions, not the values sent (the 4Zone "customize" page does reuse the ComboBox one, whose first four values match).

### Command layout

`02 02 <effect> <period lo> <period hi> <centre X> <centre Y> <wavelength x10> <wave mode> <direction>`, then stops of `<position> <R> <G> <B>` from byte 10. Period is seconds x 100. `Class_4Zone.cs:462`, `Class_24Zone.cs:459`, `Class_25Zone.cs:500`, `Class_26Zone.cs:445`, `Class_PerKey.cs:1461`. The 24, 25 and 26Zone methods are identical by diff. The 4Zone and PerKey ones write the same bytes.

### Steady, one colour

Always **two stops**: position 0 and position 100 (0x64), both the same colour.

    select: 02 01 FF x32, rest 00
    effect: 02 02 01 <7 parameter bytes> 00 RR GG BB 64 RR GG BB, rest 00

The seven parameter bytes are whatever the panel happened to hold. On a fresh start they are:

| Class | Bytes 3 to 9 | Evidence |
|---|---|---|
| 4Zone 1601/1602 | `64 00 32 32 0F 01 00` | `UC_Panel_4Zone.cs:57-63`, `:1065`; X/Y `MainWindow.cs:440` |
| 24Zone 1603/1607 | `64 00 00 00 0A 01 01` | `Class_24Zone.cs:149-159` |
| PerKey 1565 | `9C FF 32 32 0A 01 00` (first two inferred) | `UC_Panel_PerKey.cs:58-68` |
| 4Zone_V2, 25Zone, 26Zone | not found (sent by LEDKeeper2) | `UC_Panel_4Zone_V2.cs:218`, `UC_Panel_25Zone.cs:1135`, `UC_Panel_26Zone.cs:1138` |

So the sequence has the same shape in all five classes, but the parameter bytes are not identical. They keep the values of the last animated effect used (the Steady branch does not reset them), which suggests the firmware ignores them for Steady. That is an inference, not a test. The PerKey period default is -1.0, converted to an unsigned 16-bit number; C# does not define that result, and FF9C is the usual outcome.

Where the stops are built: `UC_Panel_4Zone.cs:1414-1448`, `UC_Panel_24Zone.cs:2208-2240`, `UC_Panel_PerKey.cs:4058-4083`. Steady holds one colour (`UC_Panel_4Zone.cs:136`, `UC_Panel_24Zone.cs:212`, `UC_Panel_PerKey.cs:579`).

How keys are selected first:

- PerKey and 24Zone: all keys, `02 01` + 32 x FF (`UC_Panel_PerKey.cs:4013`, `UC_Panel_24Zone.cs:2137`).
- 4Zone 1601/1602: MSI sends one select and one effect **per zone**, with only bit 0, 1, 2 or 3 of the first mask byte set (`02 01 01`, `02 01 02`, `02 01 04`, `02 01 08`), `UC_Panel_4Zone.cs:996-1071`. It uses the all-FF mask on the same chip for off and for its rainbow (`Class_4Zone.cs:511`, `:573`), so all-FF is accepted there too.

"Steady" with the default rainbow option is a different thing: fixed colours per zone (`UC_Panel_4Zone.cs:1138`, `UC_Panel_24Zone.cs:2245`).

### Off

    zone chips: 02 01 FF x32   then   02 02 00, rest 00
    PerKey:     02 01 FF x32   then   02 02 06, rest 00

`Class_4Zone.cs:511`, `Class_24Zone.cs:511`, `Class_25Zone.cs:552`, `Class_26Zone.cs:497`, `Class_PerKey.cs:1494`.

## 2. Save, cancel, startup and resume

**Save, `02 A0`.** Sent from two places:

- `SaveProfile_Device`, `MainWindow.cs:16465` to `:16714`. It runs only when the user pressed Apply or left All Sync. There is a 1000 ms wait before it, and for 4Zone_V2 a further 500 ms after the colour was handed over (`:16549-16583`).
- `PerKey_Profile_Save`, `MainWindow.cs:49525` (PerKey) and `:49738` (24Zone).

Previewing a colour does not save it.

**Cancel, `02 B0`.** Sent from:

- the Cancel button, `MainWindow.cs:48817-48838`, for every family;
- "Discard" in the unsaved-changes message, `MainWindow.cs:49963, 50110, 50267, 50538, 50691` (1604/1606/1608/2633), followed by the Cancel button handler, so those get it twice;
- a command from the background program after AI Artist sets keyboard styles, `MainWindow.cs:40469`.

The Cancel handler sends no colour for these keyboards, so the chip itself must go back to its last saved effect. That is an inference from the calling code; the firmware was not seen.

**Startup and resume.**

- 1601/1602, 1603/1607 and 1565: opening the panel sends the effect again only if the profile differs from the one last applied, or none is stored (`UC_Panel_4Zone.cs:548`, `UC_Panel_24Zone.cs:971`, `UC_Panel_PerKey.cs:1900`). Otherwise MSI relies on what the chip shows.
- 4Zone_V2, 25Zone and 26Zone: opening the panel hands the effect over again each time, unless AI Engine lighting is on (`UC_Panel_4Zone_V2.cs:131-134`; same call at `UC_Panel_25Zone.cs:194`, `UC_Panel_26Zone.cs:197`).
- Resume: the window sends nothing to these keyboards. It waits up to 20 s for another program to write `ResumeFromSuspend = FINISH` in the registry (`MainWindow.cs:39291-39345`).
- Whether LEDKeeper2 sends the lighting again at Windows startup or after resume: **not found**.

## 3. Brightness

- No brightness command is sent to any of the five families. No scaling of R, G, B was found on their send paths either.
- The main window hides the brightness slider for all twelve of its laptop keyboards (`MainWindow.cs:3330-3343`).
- The 4Zone enum names `SetBrightness = B0` and `GetBrightness = B1` next to a `Basic = 01` report ID (`Class_4Zone.cs:65-77`). Nothing uses them. They probably mean `01 B0` and `01 B1`; this is a guess and must not be sent. The other classes do not have them.
- EC byte 0xD3 is written by other modules through WMI method 25. The AI Engine picks **either** Mystic Light (if installed) **or** 0xD3, with values 0x83 on and 0x80 off (`AI_Engine_ai_a/API_AI_Engine/PluginClass.cs:245-266, 320-346`). User Scenario also writes it (`API_NB_Base_Module_new.dll/API_Base_Module/UserScenario.cs:324`). No code ties 0xD3 to an RGB keyboard. Whether it dims one: **not found**.

## 4. MsiHid_x64.dll

- **Listing:** `CM_Get_Device_Interface_ListW` with the HID GUID, present devices only (0x180001920).
- **Matching:** `openMyDevice` (0x180002120) calls 0x180001a70. It formats `VID_%04X`, `PID_%04X`, `MI_%02X`, `Col%02X` (strings at file offsets 0x25c28 to 0x25c68) and looks for them in the path, case-sensitive.
  - Nothing after the PID: accepted, MI and COL ignored.
  - `&MI_xx` follows: must equal the asked MI. If `&Colxx` follows that, it must equal the asked COL; if it does not, accepted.
  - `&Colxx` follows the PID directly: must equal the asked COL.
- **Opening:** `CreateFileW(path, GENERIC_WRITE 0x40000000, FILE_SHARE_READ | FILE_SHARE_WRITE (3), NULL, OPEN_EXISTING (3), 0, NULL)`. The `_Read` and `_Overlapped` variants ask for 0xC0000000; Overlapped adds flags 0x40000080. `HidD_GetAttributes` then has to match the VID **or** the PID, and the n-th match is returned. No match returns 0.
- **SetFeature** (0x1800022d0) is a direct call to `HidD_SetFeature` with the caller's handle, buffer and length, unchanged. It only refuses handle -1. **GetFeature** (0x1800022b0) is the same for `HidD_GetFeature`.
- **CloseDevice** (0x1800021b0): `CancelIo`, `HidD_FlushQueue`, `CloseHandle`, then **Sleep(20 ms)**.

MSI asks for MI 0, COL 0 on most chips and MI 0, COL 1 on 2411, 2633, 2654, 2655. For those four it also requires usage page 0xFF00 (`Class_4Zone.cs:264-306`, `Class_25Zone.cs:205-240`).

**Watch out for 1565.** MSI's own registry path for Windows Dynamic Lighting is `HID#VID_1462&PID_1565&Col02#...` (`MainWindow.cs:1500`), so some 1565 keyboards show several collections. By the rules above, MSI's COL 0 request would reject such a path. Do not copy the "COL 0" text match: choose the interface by its capabilities (vendor usage page, feature report length of 64).

## 5. Laptop keyboards MSI Center knows

| VID:PID | Class | MI / COL | Notes |
|---|---|---|---|
| 1462:1565 | PerKey | 0 / 0 | off is effect 6 |
| 1462:1601 | 4Zone | 0 / 0 | window sends the bytes itself |
| 0DB0:1602 | 4Zone | 0 / 0 | window sends the bytes itself |
| 0DB0:1604, 1606, 1608 | 4Zone | 0 / 0 | colour sent by LEDKeeper2 |
| 0DB0:2633 | 4Zone | 0 / 1, page FF00 | colour sent by LEDKeeper2 |
| 0DB0:2411 | 4Zone | 0 / 1, page FF00 | only in the detection code, not in any window table |
| 1462:1603 | 24Zone | 0 / 0 | window sends the bytes itself |
| 0DB0:1607 | 24Zone | 0 / 0 | window sends the bytes itself |
| 0DB0:1801 | 25Zone | 0 / 0 | colour sent by LEDKeeper2 |
| 0DB0:2654 | 25Zone | 0 / 1, page FF00 | colour sent by LEDKeeper2 |
| 0DB0:2655 | 25Zone | 0 / 1, page FF00 | only in detection and default colours (`Class_25Zone.cs:737`) |
| 0DB0:1605 | 26Zone | 0 / 0 | colour sent by LEDKeeper2 |

Evidence: constants at `Class_4Zone.cs:166-178`, `Class_24Zone.cs:121-123`, `Class_25Zone.cs:124-128`, `Class_26Zone.cs:124`, `Class_PerKey.cs:263`; the family switch at `MainWindow.cs:48814-48838`.

- **Differences in bytes per PID inside one class: none found.** Only the default colours differ (1606 and 2655) and the interface chosen. What LEDKeeper2 does per PID is **unverified**.
- **Laptop lightbar or logo devices: not found.** The "Side Light Bar" text belongs to the VIGOR GK41 desktop keyboard. PID 1620 is a STRIKE PRO WIRELESS desktop keyboard.
- Older SteelSeries laptop keyboards (1038:1122, used by `GE73_Sync.exe`) use a different protocol and are not covered here.

## 6. Delays and dangers

**Delays.** None between select and effect: both go out on one open handle, which is then closed (20 ms sleep inside CloseDevice). There is a 1000 ms wait before Save, and 100 ms before a PerKey effect if music mode was on (`UC_Panel_PerKey.cs:3594`).

**Same second byte, different report.** The report ID changes the meaning:

| Bytes | Meaning | Used by MSI |
|---|---|---|
| `01 91 01` | read firmware version (PerKey uses reply byte 4) | yes |
| `01 A0` | read layout language | yes |
| `02 A0` | save to the chip | yes |
| `01 B0`, `01 B1` | probably set / get brightness (guess) | never sent |
| `02 B0` | cancel | yes |
| `02 03`, `02 04 RGB...` | start all-sync, set sync colour | in the classes, no caller found in the window |
| `16 01`, `16 00` | Dynamic Lighting off / on, PerKey only (`Class_PerKey.cs:1514-1550`) | in the class, no caller found |
| `FF` as second byte | `ResetMCU` in the zone classes (`Class_4Zone.cs:76`) | never sent; report ID not stated |

**Never send:** any command with second byte FF, or any second byte not in the list below. No bootloader or firmware-update command was found in these five classes. The names `VID_APROM` and `PID_APROM` hint that the chips have a separate update mode, but no update PID or command appears here.

**Suggested allow-list for Wyvern:** `02 01` (all FF), `02 02` with effect 1 or the family's own off value, `02 B0`, and `02 A0` only when the user asks to keep the colour.
