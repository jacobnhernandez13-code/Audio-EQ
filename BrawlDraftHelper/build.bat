@echo off
REM Builds BrawlDraftHelper.jar (needs a JDK 17 or newer). Then double-click the jar.
cd /d "%~dp0"
if exist out rmdir /s /q out
mkdir out
javac -d out BrawlDraftHelper.java || goto fail
jar cfe BrawlDraftHelper.jar BrawlDraftHelper -C out . || goto fail
rmdir /s /q out
echo Built BrawlDraftHelper.jar - double-click it to run.
pause
exit /b 0
:fail
echo Build failed. Install a JDK 17+ (e.g. from adoptium.net) and try again.
pause
exit /b 1
