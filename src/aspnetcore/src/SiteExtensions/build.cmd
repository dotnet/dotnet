@ECHO OFF
SETLOCAL
SET RepoRoot=%~dp0..\..

CALL "%RepoRoot%\eng\build.cmd" -projects "%~dp0SiteExtensions.proj" %*
EXIT /b %ERRORLEVEL%
