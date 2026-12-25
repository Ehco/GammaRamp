# GammaRamp

**Live desktop color controls for NVIDIA and AMD displays on Windows.** Pick a monitor, move a slider and see the result on that display. One drag is one undo step.

[Download the Windows x64 app](https://github.com/Ehco/GammaRamp/releases/latest/download/GammaRamp.exe) · [Releases and checksums](https://github.com/Ehco/GammaRamp/releases) · [MIT license](LICENSE)

![GammaRamp showing a saved color profile, desktop sliders, a test landscape and the RGB response curve](docs/preview.png)

## Get started

1. Put `GammaRamp.exe` in a folder you plan to keep. Run it from there. No installer, service or admin rights are needed.
2. Select your monitor. Adjust all three channels together or choose red, green or blue. Drag a slider or type an exact number and press **Enter**. Double-click a slider to reset that control.
3. Ordinary changes save automatically as you finish editing. Choose **… → Check display** to compare the driver's reported values with the sliders.
4. Choose **Save as** to make a reusable named preset. Selecting a preset applies it to the selected monitor. The **…** menu imports and exports JSON profiles.
5. Turn on **Start with Windows** in the bottom bar or Preferences to launch GammaRamp in the tray and restore your settings at sign-in. This switch is off by default. Leave **Restore profiles after display resets** enabled in Preferences to keep your settings applied while GammaRamp runs.

Runs on x64 Windows 10 or 11 with .NET Framework 4.8 and a compatible SDR display driver. The single-file release is unsigned. You can build it from source below.

## Undo and recovery

| Action | Shortcut |
| --- | --- |
| Undo the last edit on this display | **Ctrl+Z** |
| Redo an edit | **Ctrl+Y** or **Ctrl+Shift+Z** |
| Cancel a live adjustment, or undo the last one | **Esc** |
| Save as a named preset | **Ctrl+S** |
| Restore the selected display's pre-GammaRamp colors from any app | **Ctrl+Alt+Shift+F11** |

The last shortcut works while GammaRamp is running, including in the tray. It does not need a confirmation click. Check the footer for a warning if Windows cannot register it. Ordinary undo and redo shortcuts stay inside the editor. Each monitor has 64 steps of session history.

Gamma of **1.70 or higher**, gamma below 0.70 and large changes to brightness, contrast or midtones start a 15-second safety preview. **Keep changes** saves it. If you cannot see the screen, release the mouse and wait without making further edits. The preview should revert automatically. An adjustment that loses too much tonal detail is blocked before writing.

**Restore original** uses the ramp and supported driver values captured before the first saved edit on that monitor. This also removes its automatic assignment. **Reset sliders** sets the controls to their neutral values. Those can differ from a monitor's previous calibration.

## Profiles and updates

- Settings are stored in `%AppData%\GammaRamp\Desktop\settings.json`. Atomic replacement preserves the previous file as `settings.json.bak`. Back up this folder with the app closed.
- To update, quit through the tray and replace the executable in place. If you move the file, enable **Start with Windows** from its new location. Only this switch writes the current user's Run entry, named `GammaRampDesktop`.
- Confirmed adjustments are stored separately from named presets. Editing or deleting a preset won't change another monitor's saved settings.
- Exported JSON contains a name and slider values. Importing leaves the desktop alone until you select the profile. Older GammaRamp v1 scheme files are converted approximately, one profile per display. Review each converted preset on the intended display. Raw ramp capture files are unsupported.
- The app matches a hash of the monitor's EDID when available. Duplicate monitor data and missing EDIDs can require matching by connection path. After a cable or GPU change, confirm the monitor selection and reselect a preset if needed. Mirrored outputs and ambiguous display identities are blocked.

## What the controls do

| Control | Behavior |
| --- | --- |
| Gamma | 0.50–4.00, with 1.00 neutral. Values above 1 lift midtones. Gamma alone keeps black and white fixed. |
| Brightness | Digital offset, centered at 50%. It leaves the physical backlight alone. |
| Contrast | Slope around middle gray, centered at 50%. |
| Vibrance or saturation | Driver color intensity. 50% maps to the driver default. |
| Hue | Driver rotation in degrees, limited to the range the driver exposes. |

GammaRamp builds three 256-entry, 16-bit Windows ramps. Saturation and hue use AMD's [ADL color APIs](https://gpuopen-librariesandsdks.github.io/adl/group__COLORAPI.html) or optional NVIDIA driver functions for [Digital Vibrance and hue](https://www.nvidia.com/content/Control-Panel-Help/vLatest/en-us/mergedProjects/nvdsp/CS_Adjust_Color_Settings_Advanced.htm). NVIDIA's private DVC and hue functions can change between driver releases. Unavailable controls are disabled. The app loads the installed driver libraries from Windows and distributes no driver binaries.

The preview image and curve help compare settings. Actual output depends on the display pipeline. GammaRamp uses its own slider math and profile format. It does not install ICC files or change NVIDIA Control Panel's saved slider positions.

## Automatic recovery

**Restore profiles after display resets** is on by default. GammaRamp checks each monitor every 20 seconds and after display changes, wake and unlock. It waits for two consistent readings before restoring a saved value. It skips live edits and unconfirmed previews.

If a driver restarts, rejects a write or resets the colors again, GammaRamp keeps trying without an attempt limit. It schedules follow-up checks about three seconds apart. Once the values match, it stops writing and returns to periodic checks. A disconnected monitor can recover when it returns. Other monitors continue to work independently.

Keep GammaRamp running in the tray for ongoing recovery. **Start with Windows** controls sign-in separately. If recovery is off, startup still attempts to restore the saved settings once.

## If the screen flickers or resets

Windows can [reset or silently reject gamma ramps](https://learn.microsoft.com/windows/win32/api/wingdi/nf-wingdi-setdevicegammaramp). HDR and Advanced Color outputs are excluded. Other calibration tools, games or driver utilities can also change the output. A successful readback confirms what the driver reports. It cannot measure light from the panel or rule out a short flicker.

1. Open **… → Check display** after finishing an adjustment. This reads the driver. The status line reports a match, a neutral ramp or a different curve.
2. Open Preferences and turn off **Restore profiles after display resets** to compare behavior with recovery disabled.
3. If you use another calibration utility, avoid having both programs restore the same display. The tray's **Reapply confirmed profiles** command applies saved settings immediately.

## Build and test

Use an x64 Windows machine with the [.NET SDK](https://dotnet.microsoft.com/download) 8 or newer and .NET Framework 4.8. The build script invokes the SDK compiler directly against Windows framework assemblies. No NuGet packages are needed.

```powershell
git clone https://github.com/Ehco/GammaRamp.git
Set-Location GammaRamp
.\build.ps1 -Test -Render
.\bin\GammaRamp.exe
```

The optional `-Probe` switch lists active outputs and reads supported controls without writing to the display. `-Test` exercises the ramp math, storage, rollback, simulated drivers, history and WPF editor. `-Render` produces a sample screenshot and icon in `bin`. You can also open `GammaRamp.csproj` in Visual Studio or run `dotnet build -c Release`.

The separate developer-only `bin\Tests.exe --hardware-round-trip` command **briefly changes real displays**. It requires a neutral SDR ramp and both vendor controls. It tries gamma 1.80, 55% vibrance and 3° hue on one display per GPU vendor and attempts to restore the captured settings in a finally block. Routine tests never call it.

## Contributing

Display-specific reports are welcome. Include your Windows version, GPU driver version, whether HDR is enabled, the slider values and what **Check display** reports. Remove personal monitor information before posting diagnostics. Please include a regression test for changes to the color calculations, undo history or persistence.

GammaRamp is independent of NVIDIA and AMD. Source code and original artwork are available under the [MIT license](LICENSE).
