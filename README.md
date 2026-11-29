# Elleson Wireless

A Windows app for viewing and controlling a paired Android phone over Wi-Fi. The Galaxy A24 opens first. Select **Show Redmi 15** to open the second phone in its own window.

## Build on Windows

Install the .NET 8 SDK and run:

```powershell
dotnet publish .\EllesonWireless.csproj -c Release -o .\publish
```

- Extract Android SDK Platform-Tools into `publish\tools\platform-tools`, or set `ELLESON_ADB` to the path to `adb.exe`.
- Extract the Windows scrcpy distribution into `publish\tools\scrcpy` for the embedded live view and controls.
- For fallback live video, place `ffmpeg.exe` in `publish\tools`, add it to PATH, or set `ELLESON_FFMPEG` to its path.

Open **Elleson Wireless.exe** in the publish folder. Enable Wireless debugging on the phone and pair it with the PC once. The app automatically discovers and reconnects to previously paired phones when available.

## Copy files

- In **Settings**, choose the receiving folder for each phone. The default is **Download**.
- Drag Windows files from Explorer onto **Drop files here**.
- Open **Files** and drag a phone file onto the other phone window or into an Explorer folder.
