<img src="icon.png" width="96" alt="">

# Midnight

A small Windows tray app that dims your side monitors while you game. The main display is never touched.

<img src="screenshot.png" width="420" alt="Midnight settings window">

- Press **Ctrl+Alt+D** to dim, and again to undim. Change the hotkey in settings.
- Side monitors go fully black by default. Turn off **Full black screen** to dim them instead, and set how bright they stay with the slider.
- Use a dimmed monitor to wake it: move the cursor, click or scroll there, or type in a window on it. It dims again 30 seconds after you last used it. Adjust that time in settings, from 5 seconds to 5 minutes.
- Click the tray icon for settings. Right-click it to exit.
- Turn on **Start with Windows** to have it ready in the tray after sign-in.

## Download

Get `Midnight.exe` from the [latest release](https://github.com/zeru1927/Midnight/releases/latest) and run it. It needs 64-bit Windows 10 or 11.

## Build

Double-click `build.cmd`. It uses the C# compiler that ships with Windows, so there is nothing to install.

## Good to know

Midnight dims the picture with a click-through overlay. It does not change the monitor's own backlight setting.

Settings are saved in `%AppData%\Midnight\settings.txt`.

The title font is [Chakra Petch](https://github.com/m4rc1e/Chakra-Petch), under the SIL Open Font License (`ChakraPetch-LICENSE.txt`).
