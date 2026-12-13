<h1 align = 'center'>
    <img 
        src = 'https://github.com/user-attachments/assets/0ca66aff-a5a8-4ffb-9c54-949797e1d711' 
        width = "100 
        alt = "App icon of a rainbow light bulb" 
    >
    <br>
    Dynamic Lighting Key Indicator
    <br>
</h1>

An app that uses the Windows 11 "Dynamic Lighting" API to change the color of the **`Num Lock`**, **`Caps Lock`**, and **`Scroll Lock`** keyboard keys based on their toggle status.

-------

## Features
- Set the On/Off color and brightness for each toggle key
- Set the 'default' color that applies to the rest of the keyboard
- Option to sync any toggle key's On/Off color to be the same as the default
- Control via local Windows URL protocol ( `key-lighting-indicator://` ) and parameters
- Auto-reconnects to saved device when program starts up
- Optionally change the color of the entire numpad for Num Lock, Full Keyboard for Caps Lock, etc.

## Requirements:
- Windows 11 (23H2)
- A compatible keyboard:
  - One with support for Windows 11 Dynamic Lighting, with per-key RGB
  - Wooting keyboards

## How to Download and Use
1.  Go to the [Releases](https://github.com/ThioJoe/Dynamic-Lighting-Key-Indicator/releases) page on the right.
2.  For the latest release, look under `Assets` and download the `.msix` installer and run it.
     - Note: There are two different installers available, most people want the standard one, _not_ the "UserOnly" one.      
4.  Run the installer, then configure the settings to your liking. The app will run in the background and is accessible via the system tray icon.

# Screenshot

<p align="center">
<img width="591" height="611" alt="Dynamic Lighting Key Indicator version 1.2.0 settings" src="https://github.com/user-attachments/assets/16513c15-9622-48c0-9f7e-a322054819bd" />
</p>

-------

# URL Protocol Control
You can control the application settings using the `key-lighting-indicator://` protocol. The general format is:
```
key-lighting-indicator://set?parameter1=value1&parameter2=value2
```

### Example With Command Prompt / Batch
*(Don't put quotes around the URL)*
```cmd
start key-lighting-indicator://set?global_brightness=100
```

### Example Using PowerShell
*(Qutoes seem optional)*
```powershell
Start-Process "key-lighting-indicator://set?global_brightness=100"
```

## Protocol Parameters
- `global_brightness`: Integer (0-100) - Sets brightness for all keys
- `standardkeycolor`: RGB values (e.g., "255,0,0") or "default" - Sets the color for non-toggle keys
- `numlockcolor_on`: RGB values or "default" - Sets Num Lock's active color
- `numlockcolor_off`: RGB values or "default" - Sets Num Lock's inactive color
- `capslockcolor_on`: RGB values or "default" - Sets Caps Lock's active color
- `capslockcolor_off`: RGB values or "default" - Sets Caps Lock's inactive color
- `scrolllockcolor_on`: RGB values or "default" - Sets Scroll Lock's active color
- `scrolllockcolor_off`: RGB values or "default" - Sets Scroll Lock's inactive color



## Examples

- Set global brightness to 50%:
     ```url
     key-lighting-indicator://set?global_brightness=50
     ```

- Set all non-toggle keys to red:
    ```url
    key-lighting-indicator://set?standardkeycolor=255,0,0
    ```

- Set Caps Lock colors (green when on, red when off):
    ```url
    key-lighting-indicator://set?capslockcolor_on=0,255,0&capslockcolor_off=255,0,0
    ```

- Reset Scroll Lock colors to match the standard key color:
    ```url
    key-lighting-indicator://set?scrolllockcolor_on=default&scrolllockcolor_off=default
    ```
