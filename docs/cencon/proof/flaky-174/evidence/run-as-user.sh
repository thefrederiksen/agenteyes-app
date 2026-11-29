#!/bin/sh
# Runs the Linux suite as an ordinary user (the suite's process-identity tests expect a non-root owner).
useradd -m tester >/dev/null 2>&1
chmod -R a+rwX /root/.nuget/packages /src >/dev/null 2>&1
chmod a+x /root
su tester -c "cd /src && NUGET_PACKAGES=/root/.nuget/packages DOTNET_NOLOGO=1 dotnet test tests/AgentEyes.Tests.Linux/AgentEyes.Tests.Linux.csproj -c Release --no-build $*" 2>&1
