@echo off
setlocal
call "%~1\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
rc /nologo /fo launcher.res "%~dp0launcher.rc" || exit /b 1
cl /nologo /W4 /WX /O1 /MT /GS /guard:cf /utf-8 /std:c++17 "%~dp0launcher.cpp" launcher.res /link /OUT:VGC.Launcher.exe /SUBSYSTEM:WINDOWS /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /OPT:REF /OPT:ICF /Brepro /MANIFEST:EMBED /MANIFESTUAC:NO /MANIFESTINPUT:"%~dp0launcher.manifest"
exit /b %errorlevel%
