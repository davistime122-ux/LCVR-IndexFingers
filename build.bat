@echo off
cd /d "%~dp0"
set VR=https://raw.githubusercontent.com/ValveSoftware/openvr/v2.5.1
curl -fL -o openvr_api.cs %VR%/headers/openvr_api.cs || goto fail
curl -fL -o package\OPENVR_LICENSE.txt %VR%/LICENSE || goto fail
curl -fL -o package\openvr_api.dll %VR%/bin/win64/openvr_api.dll || goto fail
set "GAME=C:\Program Files (x86)\Steam\steamapps\common\Lethal Company"
if exist "%GAME%\Lethal Company_Data\Managed\Unity.Netcode.Runtime.dll" goto havegame
echo In Steam: right-click Lethal Company, Manage, Browse local files.
set /p "GAME=Paste that folder's path here and press Enter: "
set GAME=%GAME:"=%
:havegame
dotnet build IndexFingers.csproj -c Release -o out "-p:GameDir=%GAME%" || goto fail
copy /y out\IndexFingers.dll package\ || goto fail
dotnet build helper\Helper.csproj -c Release -o helperout || goto fail
copy /y helperout\IndexFingersHelper.exe package\ || goto fail
powershell -NoProfile -Command "Compress-Archive -Force -Path package\* -DestinationPath LCVR_IndexFingers-thunderstore.zip" || goto fail
echo.
echo DONE: LCVR_IndexFingers-thunderstore.zip
pause
exit /b
:fail
echo.
echo BUILD FAILED. Copy the text above and send it to Claude.
pause
