# BLACK RAVEN — SCUM Mod Launcher

Официальный клиентский лаунчер модов сообщества Black Raven.

## Игрокам

- Репозиторий проекта: https://github.com/vitalyar300-dot/BlackRaven-Mods
- Последняя версия: https://github.com/vitalyar300-dot/BlackRaven-Mods/releases/latest
- Прямая загрузка: https://github.com/vitalyar300-dot/BlackRaven-Mods/releases/latest/download/BLACK-RAVEN.exe
- Игроку не нужно вводить адреса. Каталог модов встроен в лаунчер. Кнопка «Обновить всё» проверяет версию лаунчера, а затем синхронизирует PAK/SIG по `manifest.json`.
- Перед установкой и при каждом обновлении лаунчер автоматически сверяет `~mods` с обязательным `manifest.json`. Все посторонние и устаревшие PAK/SIG/UCAS/UTOC перемещаются в `%LOCALAPPDATA%\BlackRavenLauncher\Quarantine` с сохранением структуры папок.
- Кнопка «Очистить SCUM» убирает все модовые файлы из `~mods` в карантин, чтобы можно было играть на серверах без модов. Штатные файлы в `Content/Paks` не затрагиваются.
- При ошибке во время автоматической очистки лаунчер пытается вернуть уже перемещённые файлы.
- Для игры лаунчер устанавливает обязательные PAK/SIG в `SCUM\Content\Paks\~mods` и запускает SCUM с аргументами `-log -fileopenlog -nobattleye`.

## Публикация новой версии лаунчера

Исходный проект находится в `launcher/BlackRavenLauncher`. Версия текущей сборки — `0.4.3`. Для следующего выпуска обнови версию в `BlackRavenLauncher.csproj` и `CurrentVersion` в `MainWindow.xaml.cs`, затем отправь тег с тем же номером:

```powershell
git tag vX.Y.Z
git push origin main
git push origin vX.Y.Z
```

GitHub Actions соберёт self-contained Windows x64 EXE, рассчитает SHA-256 и опубликует оба файла в GitHub Release. Клиентские лаунчеры увидят новый релиз при следующем запуске.

## Публикация модов

Создай отдельную папку в `files/` с `mod.json` и PAK-файлом (SIG при наличии), затем пересобери манифест:

```powershell
.\Build-Manifest.ps1 -BaseUrl "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/files"
```

Опубликуй `manifest.json` и папку мода в ветке `main`. Лаунчер скачает обязательные файлы и проверит SHA-256 перед установкой. Удаление мода из `manifest.json` приведёт к удалению его ранее установленных PAK/SIG при следующей синхронизации.
