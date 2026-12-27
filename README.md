<img src="icon.png" width="96" alt="">

# Midnight

A small Windows tray app that dims your side monitors while you game. The main display is never touched.

<img src="screenshot.png" width="420" alt="Midnight settings window">

- Press **Ctrl+Alt+D** to dim, and again to undim. Change the hotkey in settings.
- Side monitors go to 10% brightness by default. Drag the slider to change it.
- Move the cursor on a dimmed monitor, or type in a window there, to wake it. It dims again 30 seconds after you last used it. Adjust that time in settings, from 5 seconds to 5 minutes.
- Click the tray icon for settings. Right-click it to exit.
- Turn on **Start with Windows** to have it ready in the tray after sign-in.

## Build

Double-click `build.cmd`. It uses the C# compiler that ships with Windows, so there is nothing to install.

## Good to know

Midnight dims the picture with a click-through overlay. It does not change the monitor's own backlight setting.

Settings are saved in `%AppData%\Midnight\settings.txt`.

The title font is [Chakra Petch](https://github.com/m4rc1e/Chakra-Petch), under the SIL Open Font License (`ChakraPetch-LICENSE.txt`).
