# BLACK RAVEN — SCUM Mod Launcher

Официальный клиентский лаунчер модов сообщества Black Raven.

## Игрокам

- Репозиторий проекта: https://github.com/vitalyar300-dot/BlackRaven-Mods
- Последняя версия: https://github.com/vitalyar300-dot/BlackRaven-Mods/releases/latest
- Прямая загрузка: https://github.com/vitalyar300-dot/BlackRaven-Mods/releases/latest/download/BLACK-RAVEN.exe
- Игроку не нужно вводить адреса. Каталог модов встроен в лаунчер. Кнопка «Обновить всё» проверяет версию лаунчера, а затем синхронизирует PAK/SIG по `manifest.json`.
- Удаляются только файлы, которыми управляет BLACK RAVEN. Их список хранится в `.blackraven-managed.json` внутри `~mods`; посторонние PAK/SIG игрока сохраняются.
- При первом переходе на 0.4.0 лаунчер подхватывает ранее опубликованные файлы Cyberpunk Katana и Mebel Craftables, чтобы в дальнейшем обновлять и удалять их автоматически.
- Для игры лаунчер устанавливает обязательные PAK/SIG в `SCUM\Content\Paks\~mods` и запускает SCUM с аргументом `-fileopenlog`.

## Публикация новой версии лаунчера

Исходный проект находится в `launcher/BlackRavenLauncher`. Обнови версию в `BlackRavenLauncher.csproj`, внеси изменения и отправь тег `vX.Y.Z`:

```powershell
git tag v0.4.1
git push origin v0.4.1
```

GitHub Actions соберёт self-contained Windows x64 EXE, рассчитает SHA-256 и опубликует оба файла в GitHub Release. Клиентские лаунчеры увидят новый релиз при следующем запуске.

## Публикация модов

Создай отдельную папку в `files/` с `mod.json` и PAK-файлом (SIG при наличии), затем пересобери манифест:

```powershell
.\Build-Manifest.ps1 -BaseUrl "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/files"
```

Опубликуй `manifest.json` и папку мода в ветке `main`. Лаунчер скачает обязательные файлы и проверит SHA-256 перед установкой. Удаление мода из `manifest.json` приведёт к удалению его ранее установленных PAK/SIG при следующей синхронизации.
