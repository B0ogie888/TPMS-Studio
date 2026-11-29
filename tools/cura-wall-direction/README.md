# Cura 5.11 для втулок TPMS Studio

## Запуск

Распакуйте **TPMS-Studio-0.1.1-windows.zip** целиком. Откройте **Cura-TPMS.exe** в корне распакованной папки, выберите принтер, сопло и материал. Можно перетащить STL прямо на этот значок. Требуется установленная UltiMaker Cura Community 5.11.0 для Windows x64. При нестандартной установке укажите её каталог в переменной окружения `TPMS_CURA_INSTALL`.

Программа запускает интерфейс установленной Cura с отдельным профилем в `%LOCALAPPDATA%\TPMS Studio\Cura Desktop 5.11`. После нарезки строка `;Generated with` в G-code содержит `5.11.0-tpms.1`. Профиль хранит выбранные принтеры между запусками. Обычным ярлыком Cura можно открыть основной профиль. Расширения, использующие gRPC движка, в эту сборку не включены.

## Что изменилось

Патч `preserve-wall-direction.patch` исправляет соединение чётных сегментов стенки в CuraEngine. Если совпали концы двух сегментов, второй сохраняется с исходными начальными и конечными координатами. Его получает штатная процедура соединения путей. В патч входят три теста GoogleTest для встречных чётных отрезков, последовательных чётных отрезков и центральной линии. `mingw-build.patch` добавляет заголовок для `std::setprecision` и выражает проверку внешней стенки в форме, совместимой с range-v3 под GCC.

Основа движка — CuraEngine 5.11.0, коммит `b3c4955847e5ef5d7dce409238a1c81ccacad92c`, лицензия AGPL-3.0-or-later. Основное приложение TPMS Studio и отдельная программа запуска распространяются под MIT. Версии и лицензии зависимостей приведены в `licenses` двоичного комплекта и в манифесте исходников. [CuraEngine 5.11.0](https://github.com/Ultimaker/CuraEngine/tree/b3c4955847e5ef5d7dce409238a1c81ccacad92c)

## Сборка из архива исходников

В **TPMS-Cura-5.11-source.zip** находятся деревья исходников с уже применёнными правками, манифест и каталог `tools/cura-wall-direction`. Для сборки на Windows x64 нужны Python 3, PowerShell, CMake, Ninja, protoc 3.21.12 и компилятор GCC для MSYS2 UCRT64. В использованном наборе GCC 16.2.0. В терминале UCRT64 зависимости устанавливаются командой:

```sh
pacman -S --needed mingw-w64-ucrt-x86_64-{gcc,libgomp,boost,range-v3,stb,tbb,libpng,polyclipping}
```

Запустите команды из корня распакованных исходников. Укажите путь к своему UCRT64 в `$ucrt`. CMake, Ninja и protoc можно передать параметрами `-CMake`, `-Ninja` и `-Protoc`, если они расположены вне PATH. Сборка использует внешние инструменты только во время компиляции.

```powershell
$ucrt = 'C:\msys64\ucrt64'
$tools = '.\tools\cura-wall-direction'
& "$tools\build-arcus.ps1" -ToolchainDirectory $ucrt -ProtobufSource .\protobuf -ArcusSource .\arcus -ProtocolFile .\engine\Cura.proto -OutputDirectory .\build\transport
python "$tools\build-engine.py" --source . --toolchain $ucrt --arcus-build .\build\transport --output .\build\TPMS-Cura-5.11\engine
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /reference:System.Windows.Forms.dll /out:build\TPMS-Cura-5.11\Cura-TPMS.exe "$tools\CuraLauncher.cs"
```

Для воспроизведения измерений используйте `tests/verify_cura_sleeves.py` из репозитория TPMS Studio. Параметр `--engine` принимает полный путь к отдельному движку. [Методика проверки STL и G-code](../../docs/cura-export.md)
