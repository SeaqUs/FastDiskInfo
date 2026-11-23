@echo off
rem FastDiskInfo portable daemon launcher.
rem Close this console window (or press Ctrl+C) to stop the daemon.
rem Keep this file ASCII only: cmd.exe reads batch files in the OEM code page,
rem so non-ASCII bytes here can swallow the following newline and break the batch.
setlocal
cd /d "%~dp0"
"%~dp0FastDiskInfo.exe" --daemon %*
