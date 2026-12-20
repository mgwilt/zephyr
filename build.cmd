@echo off
setlocal
pushd "%~dp0"
dotnet msbuild eng\Build.proj -m:1 -nologo %*
set result=%errorlevel%
popd
exit /b %result%
