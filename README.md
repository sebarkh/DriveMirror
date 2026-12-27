<p align="center">
  <img src="Assets/DriveMirror.png" width="112" alt="DriveMirror Icon" />
</p>

<h1 align="center">DriveMirror</h1>

<p align="center">
  Natywna aplikacja okienkowa na Windows (WPF / .NET 8) do dwukierunkowej synchronizacji wybranych folderów lokalnych z dowolnymi folderami na Google Drive (i innymi chmurami obsługiwanymi przez <code>rclone</code>).
</p>

---

## Funkcje

- **Dwukierunkowa synchronizacja (`PC ⇄ Google Drive`)** oparta na `rclone bisync`:
  - Natychmiastowe wykrywanie zmian lokalnych (`FileSystemWatcher` z konfigurowalnym opóźnieniem/debounce).
  - Cykliczne sprawdzanie zmian w chmurze (domyślnie co 60 s — konfigurowalne globalnie lub per para).
  - Opcjonalny tryb **Lustra jednokierunkowego (`PC → Google Drive`)** dla wybranych par.
- **Wiele niezależnych par folderów**:
  - Dodawaj dowolnie wiele par `Folder lokalny ⇄ Folder na Google Drive` jedna pod drugą.
  - Wbudowana **wizualna przeglądarka folderów Google Drive** (nawigacja po podfolderach + tworzenie nowych folderów bezpośrednio z GUI).
  - Indywidualne wstrzymywanie, ręczna synchronizacja, edycja oraz dziennik aktywności na żywo.
- **Praca w tle w zasobniku systemowym (System Tray)**:
  - Zamknięcie okna minimalizuje aplikację do traya bez przerywania synchronizacji.
  - Opcja autostartu z Windows (zminimalizowane w zasobniku).
  - Ochrona przed podwójnym uruchomieniem (ponowne otwarcie przywraca istniejące okno).
- **Bezpieczeństwo danych**:
  - Konfigurowalne rozwiązywanie konfliktów (domyślnie: zachowaj nowszy plik + utwórz kopię starszego `.conflict`).
  - Wbudowane zabezpieczenie przed przypadkowym masowym usuwaniem (>50% plików lub pusty katalog) z czytelnym potwierdzeniem w interfejsie.
  - Usunięcie pary z listy **nigdy** nie kasuje plików użytkownika.

## Wymagania

1. **Windows 10 / 11 (x64)**
2. **[rclone](https://rclone.org/)** z przynajmniej jednym skonfigurowanym dyskiem (np. `gdrive:`):
   ```powershell
   winget install Rclone.Rclone
   rclone config
   ```

## Instalacja

Pobierz gotowy instalator **`DriveMirror-Setup-1.0.0.exe`** (lub przenośny **`DriveMirror.exe`**) z zakładki **[Releases](../../releases)**.

## Budowanie ze źródeł

Wymagane: **.NET 8 SDK** (oraz opcjonalnie **Inno Setup 6** do zbudowania instalatora).

```powershell
# Budowanie samodzielnego pliku EXE (self-contained)
dotnet publish DriveMirror.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist

# Budowanie instalatora Windows (Inno Setup 6)
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" Installer\DriveMirror.iss
```

## Licencja

[MIT](LICENSE)
