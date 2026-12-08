# Changelog / Журнал змін

Each release's notes on GitHub are taken from its section here (see `.github/workflows/release.yml`). Add changes
under **Unreleased** as they are made; when releasing, rename that heading to the version (`## 0.1.6`) and push the
tag.

Опис кожного релізу на GitHub береться з його розділу тут. Нові зміни додавайте під **Unreleased**; перед релізом
перейменуйте цей заголовок на номер версії (`## 0.1.6`) і відправте тег.

## Unreleased

## 0.1.6

### Що нового
- **Свої шпалери й кольори** (Linux, Android): Налаштування → Оформлення. Будь-яка картинка як фон, її затемнення,
  прозорість карток, колір акценту, фону й карток (готові кольори або свій `#RRGGBB`). Зміни видно одразу.
- **Android сам встановлює оновлення:** «Перевірити оновлення» завантажує APK з релізу, перевіряє контрольну суму й
  ключ підпису та відкриває системне вікно встановлення.
- **З'єднання через «складні» NAT:** якщо друг за NAT, що дає кожному з'єднанню новий порт (мобільний інтернет,
  емулятор Android), з'єднання тепер встановлюється, коли хоча б одна сторона досяжна.
- Діалоги лишаються непрозорими поверх шпалер; у налаштуваннях «на цьому пристрої» замість «на цьому комп'ютері».

### Виправлено
- Невдала спроба з'єднання іноді завершувалася незрозумілою помилкою «The value needs to translate in milliseconds…»
  замість звичайного тайм-ауту.

### What's new
- **Own wallpaper and colours** (Linux, Android): Settings → Appearance. Any picture as the background, its dimming,
  card opacity, and accent, background and card colours (swatches or your own `#RRGGBB`), previewed live.
- **Android installs updates itself:** "Check updates" downloads the release APK, verifies its checksum and signing
  key, and opens the system installer.
- **Connections through NATs that give every destination its own port** (mobile networks, the Android emulator) now
  work when at least one side is reachable.
- Dialogs stay opaque over a wallpaper; the settings say "this device" instead of "this PC".

### Fixed
- A failed connection attempt could end with "The value needs to translate in milliseconds…" instead of a timeout.

## 0.1.5

### Що нового
- **Застосунок для Android:** коди запрошення, чат, лобі й пінг, віртуальна мережа через Android VPN (лише
  `10.77.x.x`, решта інтернету — як завжди). Перший підписаний APK у релізі.
- Linux- і Android-версії тепер мають спільний інтерфейс; на вузькому екрані він стає однією колонкою.
- Шрифт Comfortaa у Windows-, Linux- і Android-версіях.

### What's new
- **Android app:** invite codes, chat, lobby and ping, and the virtual network through Android's VPN (only
  `10.77.x.x`; the rest of the internet is untouched). The first signed APK in a release.
- The Linux and Android apps share one interface, which becomes a single column on narrow screens.
- The Comfortaa font in the Windows, Linux and Android apps.

## 0.1.4

### Що нового
- **Пінг і лобі:** біля кільця з'єднання видно кількість людей у лобі й середній пінг (Windows і Linux).
- Linux: застосунок пропонує надати дозвіл для віртуальної мережі (TUN) і сам перезапускає мережу.
- Linux: кнопка живлення після запуску переїжджає в кут і відкриває статус; швидка зупинка мережі; іконка в панелі
  навіть без встановлення; без рамки фокусу при Tab.
- Оновлення пропонуються лише з релізів, де є пакет для вашої системи; посилання ведуть на `ArbitaX/Astro_LAN`.

### What's new
- **Ping and lobby** beside the connection ring (Windows and Linux).
- Linux: the app offers to grant the virtual network (TUN) permission and restarts the network.
- Linux: the power button moves to the corner after starting; quicker stop; dock icon without installing; no focus
  frame when moving with Tab.
- Updates are offered only from releases that carry a package for your system; links point to `ArbitaX/Astro_LAN`.

## 0.1.3

- Windows: оновлення чекає, поки звільняться файли, і зупиняє залишені процеси Astro LAN.
- Windows: the updater waits out short file locks and stops leftover Astro LAN processes.

## 0.1.2

- **Linux:** застосунок для робочого столу, пакет `.deb` і встановлювач для Bazzite / Fedora Atomic / SteamOS.
- **Linux:** the desktop app, a `.deb` package and a per-user installer for Bazzite / Fedora Atomic / SteamOS.

## 0.1.1

- Перший реліз для Windows: кімнати через сервер, коди запрошення без сервера, теми, нікнейми, автооновлення.
- First Windows release: rooms through the server, serverless invite codes, themes, nicknames, automatic updates.
