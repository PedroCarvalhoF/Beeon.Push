@echo off
setlocal
pushd "%~dp0"
echo Beeon Push - teste local com o SDK .NET 10
echo Quando o servidor iniciar, acesse http://localhost:5187
echo Mantenha esta janela aberta durante o teste. Para sair, use Ctrl+C.
dotnet run --project src --configuration Release --no-launch-profile
if errorlevel 1 pause
popd
endlocal
