# OnAir

Switches SmartLife (Tuya) devices on while the webcam is in use, e.g. an "On Air" light outside the office.

## Projects

| Project | What it is |
|---|---|
| `src/OnAir.Core` | Tuya cloud client and token handling, webcam detection, shared settings |
| `src/OnAir.Service` | Windows service (LocalSystem) that checks the webcam every two seconds and switches the chosen devices |
| `src/OnAir.Config` | "OnAir Settings" WPF app: sign in, list devices, tick the ones to switch, test them, choose which camera to watch |

## Install

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download), because the script builds OnAir from source.

From an elevated PowerShell:

```powershell
.\scripts\install-service.ps1
```

Then open **OnAir Settings** from the Start menu, sign in, and tick the devices to switch. The service
picks up changes within a couple of seconds. You don't need to restart it. Run the script again to upgrade;
`scripts\uninstall-service.ps1` removes everything (add `-RemoveSettings` to delete the saved account as well).

## How it works

- **Webcam detection** combines two signals. The first is Windows' record of camera use, under
  `HKEY_USERS\<SID>\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam`
  (Store apps as direct subkeys, desktop apps under `NonPackaged`). An entry with `LastUsedTimeStart > 0` and
  `LastUsedTimeStop = 0` is in use right now. The service checks every signed-in user's hive.
  Windows stopped updating this after the October 2026 cumulative update.
- **Camera power state** is the second signal: USB webcams are fully powered while streaming and in a low-power state
  when idle. An app checking the camera can wake it briefly, so on its own this has to last 3 seconds before it counts.
- **Choosing a camera**: with more than one connected, OnAir Settings lets you watch just one. Windows' usage record
  doesn't say which camera is in use, so the power state decides.
- **Shared state** lives in `%ProgramData%\OnAir`. Only the service and administrators can change that folder, except
  for `Settings`, which local users can write to:
  - `Settings\settings.json`: written by the settings app. It holds the region, email, password and last sign-in tokens (both encrypted with DPAPI, machine scope), the selected devices and the chosen camera.
  - `Settings\devices.json`: the account's device list, cached by the settings app because Tuya limits how often it can be fetched.
  - `status.json`: written by the service so the settings app can show the webcam state and any errors.
- **Tokens**: tokens last about 10 days. The service refreshes them before expiry and signs in again with the
  saved password if refreshing fails. Tuya allows only one sign-in per minute, so sign-ins are rate limited.
- **Failures** are retried with backoff (5s, doubling to 2 minutes). When the service starts, it sets every selected device
  to match the current webcam state. When it stops, it turns off the devices it switched on.
- **Logs** go to the Windows Application event log, source `OnAir`.

## Caveats

- This uses Tuya's legacy `px1.tuya<region>.com/homeassistant` API (the same one SmartLifeNET used). Tuya
  deprecated it years ago and it could stop working at any time. The fallback would be local LAN control or the
  Tuya IoT Platform API.
- Only `switch`, `light` and `fan` devices are offered, because those are the types the `turnOnOff` command supports.
- The password and sign-in tokens are encrypted with machine-scope DPAPI. Any process on this PC can decrypt them, but
  they can't be decrypted from a `settings.json` copied to another machine. The email and device names aren't encrypted.
- Every local user of the PC can read and change OnAir's settings.

## Debugging

`dotnet run --project src/OnAir.Service` runs the service as a console app. Note that it **will switch the
selected devices** if `settings.json` has an account. When it runs unelevated it can only read your own registry hive, which is fine for testing.

## License

[MIT](LICENSE)
