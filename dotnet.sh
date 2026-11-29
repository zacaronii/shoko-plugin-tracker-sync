#!/bin/sh
# Runs the .NET 10 SDK in docker on this checkout: ./dotnet.sh build, ./dotnet.sh test tests/..., ./dotnet.sh publish ...
# HOST_ROOT: the host path of this folder when docker runs on a host that sees it elsewhere (default: this folder).
here=$(cd "$(dirname "$0")" && pwd)
root=${HOST_ROOT:-$here}
nuget=${HOST_NUGET:-$HOME/.nuget/packages}
exec docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e NUGET_PACKAGES=/nuget -v "$root":/src -v "$nuget":/nuget -w /src -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    mcr.microsoft.com/dotnet/sdk:10.0 dotnet "$@"
