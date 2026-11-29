#!/bin/sh
# Networked container (NOT isolated): canary on 7882 in the container's own namespace, then the planted test.
echo "interfaces: $(tail -n +3 /proc/self/net/dev | cut -d: -f1 | tr -s ' \n' ' ')"
cd /canary && dotnet build -c Release -o /tmp/canary >/dev/null 2>&1 && (dotnet /tmp/canary/canary.dll &)
while [ ! -f /tmp/canary-ready ]; do sleep 0.2; done
echo "canary listening on 127.0.0.1:7882 inside the container"
cd /src && dotnet build tests/AgentEyes.Tests.Linux/AgentEyes.Tests.Linux.csproj -c Release 2>&1 | grep -E 'Error\(s\)'
dotnet test tests/AgentEyes.Tests.Linux/AgentEyes.Tests.Linux.csproj -c Release --no-build --filter "FullyQualifiedName~Planted" 2>&1 | grep -vE "^\s*$" | head -40
echo "exit code of dotnet test: see above"
echo "canary connections accepted: $(cat /tmp/canary-count 2>/dev/null || echo 0)"
