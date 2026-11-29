#!/bin/bash
# Replays the CI step in a privileged container as a non-root user with passwordless sudo, like a runner.
apt-get update -q >/dev/null && apt-get install -y -q iproute2 sudo util-linux >/dev/null 2>&1
useradd -m runner && echo "runner ALL=(ALL) NOPASSWD:ALL" > /etc/sudoers.d/runner
chmod -R a+rwX /src /root/.nuget/packages; chmod a+x /root
cp /ev/ci-step.sh /tmp/ci-step.sh
su runner -c "cd /src && export USER=runner HOME=/home/runner NUGET_PACKAGES=/root/.nuget/packages PATH=/usr/share/dotnet:\$PATH && bash /tmp/ci-step.sh"
echo "step exit code: $?"
