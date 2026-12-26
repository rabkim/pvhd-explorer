# pVHD Explorer

[Предлагаемая дорожная карта до 1.0](ROADMAP.md)

Read-only file browser for selected Paragon pVHD backups. Browse Linux files and export individual directories without starting the backed-up OS. Windows desktop UI in Russian, cross-platform command line in English. Independent project, unaffiliated with Paragon Software.

## Быстрый старт

**Версия 0.2.0, предварительная сборка.** Для Windows x64 требуется .NET Framework 4.8. Программа работает без установки, без прав администратора и без Python. Отдельная консольная версия собирается для .NET 10.

![Просмотр тестового раздела, без данных реального пользователя](docs/preview.png)

1. Оставьте контейнер `.pvhd`, файл `.pbe` и все части `.p01`, `.p02` и далее в одном каталоге. Если есть индекс `.pfi`, оставьте его рядом.
2. Запустите `PvhdExplorer.exe`. Перетащите файл `.pvhd` или `.pfi` в окно. Если на выбор предложено несколько контейнеров, укажите нужный диск.
3. Выберите раздел слева. Кнопка `/home` открывает домашние каталоги Linux. Если у пользователя был отдельный раздел для домашних каталогов, откройте корень этого раздела.
4. Выделите объекты с помощью Ctrl или Shift. Фильтр ищет по имени в текущем каталоге. Опция «Скрытые» управляет видимостью имён с точкой и скрытых файлов FAT.
5. Нажмите «В папку» или «В TAR». Выберите место на другом исправном носителе и подтвердите экспорт. Содержимое выбранной папки включает вложенные скрытые файлы при любом положении флажка.
6. Проверьте копию перед удалением исходного архива. Рекомендуется сначала извлечь один знакомый файл, открыть его в подходящей программе и сравнить с контрольной копией, если она есть.

## Выбор способа копирования

| Режим | Результат | Когда выбрать |
| --- | --- | --- |
| В папку | Новый каталог `PVHD-…/Files` | Документы и отдельные файлы для Windows |
| В TAR | Один файл `PVHD-…/Files.tar` без сжатия | Массовая выгрузка, перенос дерева Linux, много мелких файлов |

При экспорте в обычную папку Windows программа заменяет недопустимые символы, разрешает совпадения имён числовыми суффиксами и записывает содержимое жёстких ссылок отдельно. TAR сохраняет регистр имён и жёсткие ссылки ext4 внутри выделенной группы. Распаковывайте такое дерево на файловой системе, которая различает регистр. Для имён, содержащих двоеточие или обратную косую черту, используйте обычную папку.

Программа пропускает символические ссылки, сокеты, устройства и другие специальные объекты. Она не восстанавливает права владельцев, ACL, расширенные атрибуты или загрузчик. Пропуски и переименования отображаются в итоговой сводке. Разреженные участки файлов заполняются нулями. При отмене или сбое в выходной папке остаётся `INCOMPLETE.txt`. Считайте такую копию неполной.

## Совместимость

| Область | Что реализовано |
| --- | --- |
| Контейнер | Полный pVHD с одним описателем Pei. Индекс Pdi v1, карты Pea, файлы Ped v1 и записи Pbd |
| Выбор архива | Указанный `.pvhd` или поиск соседнего контейнера по `.pfi`, `.pbe` или каталогу. Старые пути из индекса не открываются |
| Данные | Обычные и LZ4-блоки, карты секторов, один или несколько файлов. Секторы 512 или 4096 байт |
| Разметка | Первичная GPT с проверкой CRC, MBR с цепочками EBR, файловая система с нулевого смещения |
| Файлы | ext4 с экстентами и стандартными таблицами групп, FAT32 с длинными именами |
| Проверка | CRC используемых записей, границы адресов и размеры частей. Чтение только с правом `FileAccess.Read` |

Ограничения предварительной версии

- Формат изучен по одному семейству образов. Совместимость с произвольными выпусками Paragon не гарантируется. Если в папке несколько резервных копий, надёжнее указать конкретный файл `.pvhd`.
- Не поддерживаются цепочки приращений, шифрование, PBF, LVM, RAID, VHD/VHDX и другие схемы контейнеров. Файлы NTFS, exFAT, Btrfs и XFS открыть нельзя.
- Не поддерживаются ext4 с meta_bg, встроенными данными файла, непрямыми блоками вместо экстентов или шифрованием. Воспроизведение журнала и восстановление удалённых записей не выполняются.
- Максимальный размер файла индекса pVHD составляет 512 МиБ. Кэш распакованных блоков по умолчанию занимает до 128 МиБ при типичном размере блока. План экспорта и индекс занимают дополнительную память в зависимости от числа файлов.
- Проверяются только используемые блоки. Сопоставьте число файлов и содержимое с независимым источником, если он доступен. Для неизвестных архивов используйте изолированную среду.

## Как устроено чтение

Программа сопоставляет положение файла в файловой системе с блоками образа. Перед экспортом она определяет нужные записи pVHD, группирует файлы по первому физическому смещению, объединяет соседние запросы чтения и повторно использует распакованные блоки. Разворачивать исходный диск целиком не требуется. Порядок внутри фрагментированного файла сохраняется.

Скорость в окне показывает объём записанных данных за время планирования и копирования. На результат влияют скорость накопителей, расположение фрагментов, доля сжатых данных, число мелких файлов и выбранный формат вывода.

## Сборка для Windows

Потребуются PowerShell, .NET SDK 8 или новее и пакет .NET Framework 4.8 Developer Pack. Скрипт использует локальный компилятор Roslyn и стандартные сборки Windows. Внешних пакетов NuGet нет.

```powershell
.\build.ps1
.\build.ps1 -Console
```

Первая команда создаёт `dist\PvhdExplorer.exe`, вторая собирает консольное приложение `dist\PvhdCli.exe`. Релизная сборка не подписана. Перед распространением сравните хеш с хешем своей сборки или загрузки.

## Cross-platform CLI

Build the CLI from the repository root with .NET SDK 10. Run the listing first and choose the matching partition number. The destination must already exist.

```bash
dotnet build PvhdCli.csproj -c Release
app=bin/Release/net10.0/PvhdCli.dll
dotnet "$app" --list /media/backup/disk.pvhd
dotnet "$app" --list /media/backup/disk.pvhd 2 /home
dotnet "$app" --copy /media/backup/disk.pvhd 2 /home/demo/Documents /mnt/output
dotnet "$app" --tar /media/backup/disk.pvhd 2 /home/demo /mnt/output
```

Use Ctrl+C to cancel. Exit code 0 denotes completion, 1 indicates an error, and 2 indicates incorrect usage. For successful jobs check the skipped and renamed counts. The GUI and CLI share the same reader and writer.

## Tests

Python 3.10+ is needed only for development tests. The default target is the Windows desktop executable. On Linux set `PVHD_APP` to the compiled DLL.

```bash
export PVHD_APP="$PWD/bin/Release/net10.0/PvhdCli.dll"
python3 tests/test_reader.py
python3 tests/benchmark.py
```

```powershell
python tests/test_reader.py
python tests/benchmark.py
```

The tests generate synthetic records with deterministic contents. They cover split and single-part backups, GPT, MBR, ext4, FAT32, non-aligned offsets, LZ4 matches, sparse regions, hard links, Unicode, duplicate names on Windows, missing parts, invalid checksums and incomplete output. They compare source digests before and after a successful extraction.

The benchmark writes uncompressed TAR files in three runs per scenario. It checks every output file and prints median throughput. Its small, highly compressible fixtures are typically cached. It does not predict total time for a large external disk.

When reporting a problem, include the application version, backup type, operating system and a redacted error message. Avoid uploading personal archives, directory listings and credentials.
