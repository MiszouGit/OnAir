# OnAir

Switches SmartLife (Tuya) devices on while the webcam is in use, e.g. an "On Air" light outside the office.

## Projects

| Project | What it is |
|---|---|
| `src/OnAir.Core` | Tuya cloud client and token handling, webcam detection, shared settings |
| `src/OnAir.Service` | Windows service (LocalSystem) that polls the webcam once a second and switches the chosen devices |
| `src/OnAir.Config` | "OnAir Settings" WPF app: sign in, list devices, tick the ones to switch, test them |

## Install

From an elevated PowerShell:

```powershell
.\scripts\install-service.ps1
```

Then open **OnAir Settings** from the Start menu, sign in, and tick the devices to switch. The service
picks up changes within a second. You don't need to restart it. Run the script again to upgrade;
`scripts\uninstall-service.ps1` removes everything (add `-RemoveSettings` to delete the saved account as well).

## How it works

- **Webcam detection**: Windows records camera use under
  `HKEY_USERS\<SID>\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam`
  (Store apps as direct subkeys, desktop apps under `NonPackaged`). An entry with `LastUsedTimeStart > 0` and
  `LastUsedTimeStop = 0` is in use right now. The service checks every signed-in user's hive.
- **Shared state** lives in `%ProgramData%\OnAir`:
  - `settings.json`: written by the settings app. It holds the region, email, password (DPAPI, machine scope), the last access token and the selected devices.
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
- The password is encrypted with machine-scope DPAPI. Any process on this PC can decrypt it, but a copied
  `settings.json` is useless on another machine.

## Debugging

`dotnet run --project src/OnAir.Service` runs the service as a console app. Note that it **will switch the
selected devices** if `settings.json` has an account. When it runs unelevated it can only read your own registry hive, which is fine for testing.
