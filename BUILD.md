# Сборка из исходников

Выполняйте команды из корня проекта в чистой копии. Для сборки нужны инструменты разработчика. Для обычной работы достаточно приложения из соответствующего выпуска.

## macOS 13+ · Apple Silicon

Установите инструменты командной строки Xcode. В Terminal выполните

```sh
bash macos/test.sh
bash macos/build.sh
codesign --verify --strict "macos/build/LocalRedact Community.app"
```

Тесты используют временный каталог, встроенный классификатор и вымышленный пакет example.json. Приложение создаётся в macos/build с локальной подписью.

## Windows x64

Для проверки ядра достаточно .NET SDK 10. Из PowerShell выполните

```powershell
$testRoot = Join-Path ([System.IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
dotnet run --project windows/Tests -- $testRoot
```

Проверьте, что в конце появилось `ALL TESTS PASSED`. Тесты создают синтетические файлы в указанном временном каталоге. Они не требуют OCR, ключей или сервера ИИ.

### Сборка EXE со встроенным OCR

Понадобятся PowerShell 7, tar.exe, Python 3.9+ и Node.js 24 для распаковки Zstandard. Скачайте LocalRedact-Community-1.0.0-rc.2-OCR-sources.zip из того же выпуска в родительский каталог проекта. Этот архив нужен при подготовке сборки. Его не нужно устанавливать на компьютер пользователя.

```powershell
python windows/prepare_ocr.py ../LocalRedact-Community-1.0.0-rc.2-OCR-sources.zip
if ($LASTEXITCODE -ne 0) { throw "Ошибка подготовки OCR" }
./windows/build.ps1 -OcrDirectory ./windows/build/ocr
```

Сценарий проверяет SHA-256 исходного архива, загружает пакеты MSYS2 по манифесту, проверяет их суммы и содержимое 40 файлов. Загруженные пакеты остаются в windows/build/packages. Для повторной подготовки укажите новый каталог через `--output` и добавьте `--offline`, если все пакеты уже есть в кеше. Готовый каталог не перезаписывается.

Сборка загружает PDFium с проверкой SHA-256 и зависимости NuGet. Версия встроенной .NET по умолчанию 10.0.16. Готовый файл находится в windows/dist/single-file-win-x64/LocalRedactCommunity.exe. Код восстановления и правила входят в приложение. Запустите демонстрацию и проверьте PDF со сканом на Windows.

### Упаковка для распространения

См. [условия OCR](OCR-SOURCES.md). Для той же конфигурации rc.2 возьмите THIRD-PARTY-NOTICES.zip из архива Windows и соответствующий OCR-sources.zip. После изменения зависимостей обновите уведомления, манифесты, версии и контрольные суммы. В macOS передайте упаковщику пути к обоим приложениям, новому каталогу выпуска и двум ZIP.

```sh
python3 packaging/package.py "macos/build/LocalRedact Community.app" \
  windows/dist/single-file-win-x64/LocalRedactCommunity.exe \
  dist ../THIRD-PARTY-NOTICES.zip ../LocalRedact-Community-1.0.0-rc.2-OCR-sources.zip
(cd dist && shasum -a 256 -c SHA256SUMS.txt)
```

Сохраняйте доступ к исходникам OCR вместе с Windows-архивом. Контрольные суммы сверяют содержимое файлов. Они не подтверждают личность издателя.
