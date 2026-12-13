@echo off
rem Gera o instalador do PhantomOverlay para Windows, igual ao GitHub Actions (.github\workflows\publicar.yml):
rem   1. publica o app (pasta self-contained, nao arquivo unico)
rem   2. compacta a pasta (payload)
rem   3. publica o instalador (arquivo unico) com o payload embutido
rem Saida em ..\PhantomOverlay-dist\:
rem   PhantomOverlay-Setup-win-x64.exe, PhantomOverlay-portable-win-x64.zip, SHA256SUMS.txt
rem Uso: publicar.bat [win-x64^|win-x86^|win-arm64] [--sem-pausa]
rem A versao vem de <Version> em src\PhantomOverlay.App\PhantomOverlay.App.csproj (ou da variavel VERSION, se definida).
setlocal EnableExtensions
cd /d "%~dp0"

set "RID=win-x64"
set "PAUSA=1"
:args
if "%~1"=="" goto argsok
if /i "%~1"=="--sem-pausa" (set "PAUSA=") else if /i "%~1"=="x86" (set "RID=win-x86") else (set "RID=%~1")
shift
goto args
:argsok

if not defined VERSION (
    for /f "usebackq delims=" %%V in (`dotnet msbuild src\PhantomOverlay.App\PhantomOverlay.App.csproj -nologo -getProperty:Version`) do set "VERSION=%%V"
)
if not defined VERSION (
    echo Nao consegui ler a versao do PhantomOverlay.App.csproj.
    goto falhou
)

set "WORK=%~dp0artifacts"
set "APPDIR=%WORK%\app-%RID%"
set "PAYLOAD=%WORK%\app-%RID%.zip"
set "SETUPDIR=%WORK%\setup-%RID%"
if defined PHANTOM_DIST (set "OUT=%PHANTOM_DIST%") else (set "OUT=%~dp0..\PhantomOverlay-dist")
set "SETUP=PhantomOverlay-Setup-%RID%.exe"
set "PORTABLE=PhantomOverlay-portable-%RID%.zip"

echo PhantomOverlay %VERSION% (%RID%)
echo.
if exist "%WORK%" rmdir /s /q "%WORK%"
rmdir /s /q src\PhantomOverlay.App\obj\Release >nul 2>&1
rmdir /s /q src\PhantomOverlay.Installer\obj\Release >nul 2>&1

echo [1/4] Publicando o app ...
dotnet publish src\PhantomOverlay.App\PhantomOverlay.App.csproj -c Release -r %RID% --self-contained true -p:PublishSingleFile=false -p:DebugType=None -p:Version=%VERSION% -o "%APPDIR%" -nologo -v q
if errorlevel 1 goto falhou
rem Simbolos nativos do SkiaSharp/HarfBuzz (~100 MB) nao servem ao usuario.
del /s /q "%APPDIR%\*.pdb" >nul 2>&1

echo [2/4] Compactando o pacote ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.IO.Compression.FileSystem; [IO.Compression.ZipFile]::CreateFromDirectory($env:APPDIR, $env:PAYLOAD, [IO.Compression.CompressionLevel]::Optimal, $false)"
if errorlevel 1 goto falhou

echo [3/4] Publicando o instalador com o app embutido ...
dotnet publish src\PhantomOverlay.Installer\PhantomOverlay.Installer.csproj -c Release -r %RID% --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:Version=%VERSION% "-p:PayloadZip=%PAYLOAD%" -o "%SETUPDIR%" -nologo -v q
if errorlevel 1 goto falhou

echo [4/4] Montando a pasta de saida ...
if not exist "%OUT%" mkdir "%OUT%"
del /q "%OUT%\PhantomOverlay-Setup-*.exe" "%OUT%\PhantomOverlay-portable-*" "%OUT%\SHA256SUMS.txt" >nul 2>&1
copy /y "%SETUPDIR%\PhantomOverlay-Setup.exe" "%OUT%\%SETUP%" >nul
if errorlevel 1 goto falhou
rem Versao portatil: a mesma pasta do app + LEIA-ME (sem install.json, entao nao se atualiza sozinha).
copy /y "LEIA-ME.txt" "%APPDIR%\LEIA-ME.txt" >nul
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.IO.Compression.FileSystem; [IO.Compression.ZipFile]::CreateFromDirectory($env:APPDIR, (Join-Path $env:OUT $env:PORTABLE), [IO.Compression.CompressionLevel]::Optimal, $false); Set-Location $env:OUT; Get-ChildItem -File -Filter 'PhantomOverlay-*' | Sort-Object Name | ForEach-Object { (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower() + '  ' + $_.Name } | Out-File SHA256SUMS.txt -Encoding ascii"
if errorlevel 1 goto falhou

echo.
echo Pronto: %OUT%
for %%F in ("%OUT%\%SETUP%") do echo   %%~nxF  %%~zF bytes  (%%~tF)
for %%F in ("%OUT%\%PORTABLE%") do echo   %%~nxF  %%~zF bytes
echo.
type "%OUT%\SHA256SUMS.txt"
if defined PAUSA pause
exit /b 0

:falhou
echo.
echo FALHOU. Veja os erros acima.
if defined PAUSA pause
exit /b 1
