# LocalRedact Community

[Русский](README.md) · English

LocalRedact searches Russian-language documents and pasted text for names, contact details, network addresses, credentials and other sensitive values. Review the matches, mark omissions and replace selected values with short labels. The built-in rules work offline without an account or AI model.

## Try the release candidate

Download the archive for your platform from [Releases](https://github.com/Villakor/LocalRedact/releases) when available. Extract it before launching. The Windows build is unsigned. The macOS app has a local signature and has not been notarized. Respect your device’s security settings.

| Platform | Application | Scanned PDF support |
| --- | --- | --- |
| macOS 13+ on Apple Silicon | LocalRedact Community.app | No built-in OCR |
| Windows x64 | LocalRedactCommunity.exe | Built-in Russian and English OCR |

The interface is in Russian. Choose **Быстрый старт → Обезличить пример** to try a synthetic example. You should see labels such as `<EMAIL_1>` and `<IP_1>`.

For pasted text, choose **Обезличить текст…** on macOS or **Вставить текст** on Windows. Select **Найти совпадения**, review the matches and choose **Обезличить выбранное**. For files, choose an output folder and review the preview before processing.

## Limits and privacy

TXT, LOG, CSV, JSON, XLSX, DOC, DOCX and PDF are supported. DOC layout can change. On Mac, formats other than TXT, LOG and CSV have a 16 MiB input limit. Always inspect the report and output, including formulas, attachments, images and metadata. Skipped regions can retain sensitive content.

If you enable recovery before processing, the encrypted map stores original values for reversible labels. Keep the map and password separate. Recovery requires intact labels. Permanent removals and raster masks cannot be reversed. Dictionaries and rule packages are stored in plain text. Keep AI disabled for offline use. OpenCode can forward content to a remote provider.

## Building and reporting issues

On Apple Silicon with Xcode command line tools, run `bash macos/test.sh` and `bash macos/build.sh`. With .NET SDK 10, run `dotnet run --project windows/Tests -- ./windows/build/test-data` in a fresh checkout. To build the Windows application, use Python 3.9+, Node.js 24 and PowerShell 7. Place the matching OCR sources archive one directory above the checkout.

```powershell
python windows/prepare_ocr.py ../LocalRedact-Community-1.0.0-rc.2-OCR-sources.zip
if ($LASTEXITCODE -ne 0) { throw "OCR preparation failed" }
./windows/build.ps1 -OcrDirectory ./windows/build/ocr
```

Dependency downloads require network access. See the [build guide](BUILD.md) and [OCR redistribution notes](OCR-SOURCES.md) in Russian. The project’s own code uses the [MIT license](LICENSE). Third-party components retain their licenses.

Use fictional examples for bug reports. Never post real documents, credentials, maps or sensitive logs. For security concerns, follow [SECURITY.md](SECURITY.md) and request a private channel if needed.
