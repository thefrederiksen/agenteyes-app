#!/bin/sh
# Runs the port-touching classes N times, one process after another, and prints one line per run.
N=$1; shift
F='FullyQualifiedName~HeadlessControlServerFramingTests|FullyQualifiedName~HeadlessControlServerDisposeTests|FullyQualifiedName~ProductPortGuardTests|FullyQualifiedName~ProductPortIsolatedNetworkTests'
pass=0
i=1
while [ $i -le $N ]; do
  out=$(dotnet test /src/tests/AgentEyes.Tests.Linux/AgentEyes.Tests.Linux.csproj -c Release --no-build --filter "$F" 2>&1 | tee -a /tmp/full-$$.txt | grep -E "Passed!|Failed!")
  echo "run $i: $out"
  case "$out" in *Passed!*) pass=$((pass+1));; esac
  i=$((i+1))
done
echo "LOOP RESULT: $pass/$N passed"
