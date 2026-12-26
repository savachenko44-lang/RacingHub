# FFBeast Racing Hub 0.5.0

## English

A major update with a new look, a redesigned interface, wheel base backup and restore, and improved profile and game management.

FFBeast Racing Hub is an independent project by Sava and is not an official FFBeast application.

### What's new

- New graphite interface with blue accents and simpler navigation.
- Base Settings page with FFB Effects, Engineering and Backup & Restore tabs.
- Wheel base backup and restore: save available base and periphery settings to a JSON file and restore them through the normal safe write path.
- Profiles → Presets: search, colour-only comparison and context-menu rename, duplicate and delete.
- Profiles → Games: local game icons from EXE files, inline preset binding and Power Limit permission; game management moved out of Settings.
- Updated Main page with the live wheel, rotation range, quick preset selection and FFB graph.
- Performance and interface stability improvements: faster startup and large preset lists, smoother live updates and more reliable UI behavior.
- Updated Pedals and Periphery styling with taller pedal curve graphs.
- Branded installer and shortcuts using the FFBeast Racing Hub name and existing RH icon.
- Application name updated to **FFBeast Racing Hub**; internal identifiers and user data paths are unchanged.

### Downloads

- **Installer** — `RacingHub-0.5.0-win-x64-Setup.exe`, no administrator rights required.
- **Portable** — `RacingHub-0.5.0-win-x64.zip`, no installation required.
- SHA-256 checksums are provided in `.sha256` files and `SHA256SUMS.txt`.

### Updating from 0.4.0

Close Racing Hub / FFBeast Racing Hub, install the new version or extract the portable archive into a new folder, and launch the application. Existing settings, presets, game bindings, Power Limit permissions and pedal curves are preserved. Before downgrading to an older version, back up `%LOCALAPPDATA%\RacingHub`.

### Known limitations

- Windows 11 x64 is the tested OS; Windows 10 has not been tested.
- The executables and installer are not digitally signed; Windows SmartScreen may show a warning.
- Updating is manual — the app checks GitHub Releases and notifies you, but never downloads or installs updates automatically.
- Available settings depend on the controller capabilities and license; compatibility with all firmware versions is not guaranteed.
- Backup & Restore covers wheel base settings, not app settings, Racing Pedals, license or firmware. Restore does not save to controller flash automatically; use Save & Reboot for that.
- The minimum window client area is 1280×720 DIP; at 150–200% scaling on a 1920×1080 display the minimum window may not fit fully on screen.

[Full changelog](https://github.com/savachenko44-lang/RacingHub/blob/v0.5.0/CHANGELOG.md)

---

## Русский

Крупное обновление с новым оформлением, переработанным интерфейсом, резервным копированием настроек рулевой базы и улучшенным управлением профилями и играми.

FFBeast Racing Hub — независимый проект автора Sava и не является официальным приложением FFBeast.

### Что нового

- Новый графитовый интерфейс с синими акцентами и более простой навигацией.
- Страница «Настройки базы» с вкладками «Эффекты FFB», «Инженерные настройки» и «Резервное копирование».
- Резервное копирование и восстановление настроек рулевой базы: сохраните доступные настройки базы и периферии в JSON-файл и восстановите их обычным безопасным путём записи.
- «Профили → Пресеты»: поиск, сравнение только цветом и контекстное меню для переименования, дублирования и удаления.
- «Профили → Игры»: значки игр локально из EXE-файлов, привязка пресета и разрешение Power Limit прямо в строке; управление играми перенесено из «Настроек».
- Обновлённая главная страница с отображением угла поворота руля в реальном времени, диапазоном вращения, быстрым выбором пресета и графиком FFB.
- Повышены производительность и стабильность интерфейса: ускорены запуск и работа с большими списками пресетов, улучшены плавность обновления интерфейса и надёжность его поведения.
- Обновлённое оформление «Педалей» и «Периферии», увеличенные графики кривых педалей.
- Фирменный установщик и ярлыки с названием FFBeast Racing Hub и существующей иконкой RH.
- Название приложения обновлено до **FFBeast Racing Hub**; внутренние идентификаторы и пути пользовательских данных не изменены.

### Скачать

- **Установщик** — `RacingHub-0.5.0-win-x64-Setup.exe`, без необходимости прав администратора.
- **Портативная версия** — `RacingHub-0.5.0-win-x64.zip`, установка не требуется.
- Контрольные суммы SHA-256 предоставляются в файлах `.sha256` и `SHA256SUMS.txt`.

### Обновление с 0.4.0

Закройте Racing Hub / FFBeast Racing Hub, установите новую версию или распакуйте портативный архив в новую папку и запустите приложение. Существующие настройки, пресеты, привязки игр, разрешения Power Limit и кривые педалей сохраняются. Перед откатом на старую версию сделайте резервную копию `%LOCALAPPDATA%\RacingHub`.

### Известные ограничения

- Протестированная ОС — Windows 11 x64; Windows 10 не тестировалась.
- Исполняемые файлы и установщик не имеют цифровой подписи; Windows SmartScreen может показать предупреждение.
- Обновление выполняется вручную — приложение проверяет GitHub Releases и сообщает о новой версии, но никогда не скачивает и не устанавливает обновления автоматически.
- Доступность параметров зависит от возможностей контроллера и лицензии; совместимость со всеми версиями прошивок не гарантируется.
- Резервное копирование охватывает настройки рулевой базы, но не настройки приложения, Racing Pedals, лицензию или прошивку. Восстановление не сохраняет настройки во флеш-память контроллера автоматически — для этого используйте «Сохранить и перезапуск».
- Минимальная клиентская область окна — 1280×720 DIP; при масштабировании 150–200% на экране 1920×1080 минимальное окно может не помещаться полностью.

[Полный список изменений](https://github.com/savachenko44-lang/RacingHub/blob/v0.5.0/CHANGELOG_RU.md)
