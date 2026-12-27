# JDriveCompare

Confronto tra Google Drive, OneDrive e cartelle locali: **cerca** se i file di un drive sono già nell'altro, **confronta** due cartelle, **trova doppioni**. Sola lettura.

- **Windows** (`src/JDriveCompare.Windows`): WPF + Blazor, usa **rclone** e i remote già configurati.
- **Android** (`src/JDriveCompare`): .NET MAUI Blazor Hybrid, usa le API di **Microsoft Graph** e **Google Drive**.
- Interfaccia condivisa in `src/JDriveCompare.UI`, logica in `src/JDriveCompare.Core` (testata in `tests/`).

Guida: https://gennaro-russo.github.io/JDriveCompare/

## Compilare

```bash
dotnet test tests/JDriveCompare.Tests
# Windows (anche da Linux)
dotnet publish src/JDriveCompare.Windows -c Release -r win-x64 --self-contained true -o publish/win
# Android (firma da firma/firma.props, esclusa da git)
dotnet publish src/JDriveCompare -f net10.0-android -c Release -p:AndroidPackageFormat=apk
# Google: compila con il tuo client ID iOS (parte prima di .apps.googleusercontent.com)
#   -p:GoogleClientIdPrefix=1234567890-abcdef
```

Aggiornamenti Windows: aumenta `Version`, `AssemblyVersion` e `FileVersion`, pubblica la cartella con `rclone.exe`, poi `scripts/pubblica-windows.py <cartella> "note"`.

Aggiornamenti APK: `scripts/pubblica-aggiornamento.sh <apk> "note"`, poi commit di `docs/update`.
