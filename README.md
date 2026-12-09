# ExtDrive

Настольное приложение для Windows на WPF (.NET 8 / 10) в стиле Fluent ([WPF-UI](https://github.com/lepoco/wpfui)):
светлая и тёмная темы (и «Системная»), английский и русский интерфейс, MSI-установщик,
автообновление из релизов GitHub.

## Сборка

Нужен .NET SDK (см. `global.json`); для обоих целевых фреймворков поставьте SDK всех используемых версий.

```powershell
dotnet build ExtDrive.sln -c Release
dotnet test tests/ExtDrive.Core.Tests -c Release
dotnet run --project src/ExtDrive.App -f net10.0-windows
```

Автономный exe (без установленного .NET):

```powershell
dotnet publish src/ExtDrive.App -f net10.0-windows -p:PublishProfile=win-x64-standalone
```

MSI локально (PowerShell 7, WiX 5):

```powershell
dotnet tool install --global wix --version 5.0.2
wix extension add --global WixToolset.UI.wixext/5.0.2
dotnet publish src/ExtDrive.App -f net10.0-windows -p:PublishProfile=win-x64-standalone -o publish/standalone
./installer/Build-Msi.ps1 -PublishDirectory publish/standalone -DotNetMajor 10 -ProductVersion 0.1.0
```

## Строки интерфейса

Таблица строк — `src/ExtDrive.App/Localization/generate_strings.py` (ключ, English, русский).
После правки: `python3 src/ExtDrive.App/Localization/generate_strings.py` и коммит всех трёх файлов.
В XAML: `Text="{loc:Tr Key}"`, в коде: `Loc.Get("Key")`, `Loc.Format("Key", args)`.

## Релиз

```bash
git tag v0.1.0 && git push origin v0.1.0
```

Workflow `release` собирает варианты, проверяет MSI и публикует релиз с файлами
`ExtDrive-netN-win-x64.msi`, `…-standalone.zip`, `…-win-x64.zip` и `SHA256SUMS.txt`.
Тег `v1.2.3-beta.1` публикует предварительный релиз.
Программа находит новые релизы в «Настройки → Обновления».
