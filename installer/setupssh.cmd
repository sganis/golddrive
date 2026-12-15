:: installer/setupssh.cmd
:: Set up SSH key authentication for Golddrive from a terminal.
:: Usage: setupssh [user@]host [port]
::
:: Creates %USERPROFILE%\.ssh\id_rsa if missing (the key the app and the CLI
:: use), installs its public key on the host (ssh.exe asks for the password),
:: then checks that key login works. Safe to run again at any time.
@echo off
setlocal EnableExtensions DisableDelayedExpansion

if "%~1"=="" goto usage
if "%~1"=="/?" goto usage
if /i "%~1"=="-h" goto usage
if /i "%~1"=="--help" goto usage

set "HERE=%~dp0"
set "RHOST=%~1"
set "RUSER="
set "PORT=%~2"
if not defined PORT set "PORT=22"
for /f "tokens=1,* delims=@" %%a in ("%~1") do if not "%%b"=="" (set "RUSER=%%a" & set "RHOST=%%b")
if not defined RHOST goto usage
if "%RHOST%"=="%~1" if not "%RHOST:@=%"=="%RHOST%" goto usage
for /f "delims=0123456789" %%x in ("%PORT%") do (echo error: port must be a number: %PORT%& exit /b 1)

:: default user is the Windows user; lower case, like the app
if not defined RUSER set "RUSER=%USERNAME%"
for %%L in (a b c d e f g h i j k l m n o p q r s t u v w x y z) do call set "RUSER=%%RUSER:%%L=%%L%%"

call :findtool ssh SSH || exit /b 1
call :findtool ssh-keygen KEYGEN || exit /b 1

set "SSHDIR=%USERPROFILE%\.ssh"
set "KEY=%USERPROFILE%\.ssh\id_rsa"
set "LOG=%TEMP%\setupssh-%RANDOM%%RANDOM%"
set "RC=1"

echo Setting up SSH keys for %RUSER%@%RHOST% port %PORT%

:: 1. key pair, same type and format the app generates
if not exist "%SSHDIR%\" mkdir "%SSHDIR%" || goto done
if exist "%KEY%" goto haskey
if exist "%KEY%.pub" del /f /q "%KEY%.pub"
echo Generating key %KEY%
"%KEYGEN%" -q -t rsa -b 4096 -m PEM -N "" -f "%KEY%" <nul
if errorlevel 1 (echo error: ssh-keygen failed & goto done)
:haskey
call :fixacl
:: always derive the public key from the private key, so the pair matches
"%KEYGEN%" -y -P "" -f "%KEY%" >"%LOG%.pub" 2>"%LOG%" <nul
if errorlevel 1 (
    type "%LOG%"
    echo error: cannot read %KEY%
    echo It may be protected by a passphrase. Golddrive needs a key without one.
    goto done
)
move /y "%LOG%.pub" "%KEY%.pub" >nul || goto done

:: 2. already working?
call :trykey && goto ok
findstr /c:"Permission denied" "%LOG%" >nul || goto connfail

:: 3. install the public key; ssh.exe prompts for the password itself.
:: Runs under sh so it works whatever the login shell is (bash, tcsh...).
:: Adds the key once, fixes .ssh permissions and the missing final newline.
set "R=umask 077; cd || exit 1; f=.ssh/authorized_keys; t=$f.golddrive;"
set "R=%R% mkdir -p .ssh && chmod 700 .ssh && touch $f && chmod 600 $f || exit 1;"
set "R=%R% tr -d \\r | head -n 1 > $t || exit 1;"
set "R=%R% grep -q . $t || { rm -f $t; echo no public key received >&2; exit 1; };"
set "R=%R% grep -qxF -f $t $f || { test -s $f && tail -c 1 $f | grep -q . && echo >> $f; cat $t >> $f; } || { rm -f $t; exit 1; };"
set "R=%R% rm -f $t; chmod go-w . 2>/dev/null; exit 0"
echo.
echo Installing the public key on %RHOST%.
echo Enter the password for %RUSER%@%RHOST% when asked.
type "%KEY%.pub" | "%SSH%" -p %PORT% -o PubkeyAuthentication=no -o StrictHostKeyChecking=accept-new -o ConnectTimeout=20 %RUSER%@%RHOST% "sh -c '%R%'"
if errorlevel 1 (echo error: could not install the public key on %RHOST% & goto done)

:: 4. verify
call :trykey && goto ok
type "%LOG%"
echo error: the key was installed but key login still fails.
echo Check that the server allows public keys for %RUSER% (sshd_config).
goto done

:ok
echo SSH key authentication OK for %RUSER%@%RHOST%. Golddrive can now mount drives on this host.
set "RC=0"
goto done

:connfail
type "%LOG%"
set "KH=%RHOST%"
if not "%PORT%"=="22" set "KH=[%RHOST%]:%PORT%"
findstr /c:"Host key verification failed" "%LOG%" >nul && (
    echo error: the host key of %RHOST% changed. If that is expected, remove the old one with:
    echo     "%KEYGEN%" -R %KH%
    goto done
)
echo error: cannot connect to %RHOST% port %PORT%
goto done

:done
del /f /q "%LOG%" "%LOG%.out" "%LOG%.pub" 2>nul
exit /b %RC%

:: try key login with exactly this key; output in %LOG%
:trykey
"%SSH%" -p %PORT% -i "%KEY%" -o IdentitiesOnly=yes -o PreferredAuthentications=publickey -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o ConnectTimeout=20 %RUSER%@%RHOST% "echo golddrive-ok" >"%LOG%.out" 2>"%LOG%" <nul
findstr /c:"golddrive-ok" "%LOG%.out" >nul
exit /b %errorlevel%

:: ssh refuses a private key that other users can read
:fixacl
set "SID="
for /f "tokens=2 delims=," %%s in ('"%SystemRoot%\System32\whoami.exe" /user /fo csv /nh') do set "SID=%%~s"
if not defined SID exit /b 0
"%SystemRoot%\System32\icacls.exe" "%KEY%" /inheritance:r /grant:r "*%SID%:F" >nul 2>&1 || echo warning: could not restrict permissions on %KEY%
exit /b 0

:: find NAME.exe next to this script, else in PATH; store full path in VAR
:findtool
if exist "%HERE%%~1.exe" (set "%~2=%HERE%%~1.exe" & exit /b 0)
for %%P in (%~1.exe) do if not "%%~$PATH:P"=="" (set "%~2=%%~$PATH:P" & exit /b 0)
echo error: %~1.exe not found in %HERE% or in PATH
exit /b 1

:usage
echo Set up SSH key authentication for Golddrive.
echo.
echo Usage: setupssh [user@]host [port]
echo.
echo   user   remote user, default: your Windows user in lower case
echo   port   SSH port, default: 22
echo.
echo Example: setupssh myserver
echo          setupssh john@myserver 2222
exit /b 1
