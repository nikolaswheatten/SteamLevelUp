# Сторонние компоненты

SteamLevelUp использует следующие библиотеки. В готовой сборке они лежат рядом с `SteamLevelUp.exe` отдельными файлами `.dll`.

| Библиотека | Лицензия | Ссылка |
|---|---|---|
| SteamKit2 | LGPL-2.1 | https://github.com/SteamRE/SteamKit |
| QRCoder | MIT | https://github.com/Shane32/QRCoder |
| System.Security.Cryptography.ProtectedData | MIT | https://github.com/dotnet/runtime |
| .NET Runtime (в готовой сборке) | MIT | https://github.com/dotnet/runtime |

SteamKit2 распространяется под LGPL-2.1 и поставляется без изменений отдельной библиотекой `SteamKit2.dll`, которую можно заменить своей сборкой. Исходный код SteamKit2 доступен по ссылке выше.

## Данные

Приложение во время работы скачивает общедоступные данные:

- каталог цен карточек из релиза [SNOYP/SteamT-Data](https://github.com/SNOYP/SteamT-Data);
- размеры наборов карточек с [SteamCardExchange](https://www.steamcardexchange.net/).

Эти данные не входят в репозиторий и принадлежат их авторам.
