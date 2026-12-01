#!/bin/sh
set -e
mkdir -p /var/lib/aiursoft-licenseServer
chown www-data:www-data /var/lib/aiursoft-licenseServer

# Bootstrap config if missing (matching Docker entrypoint pattern)
if [ ! -f /etc/aiursoft-licenseServer/appsettings.json ]; then
    cp /usr/share/aiursoft-licenseServer/appsettings.json /etc/aiursoft-licenseServer/appsettings.json
fi
# Replace /usr/share copy with symlink to /etc
rm -f /usr/share/aiursoft-licenseServer/appsettings.json
ln -sf /etc/aiursoft-licenseServer/appsettings.json /usr/share/aiursoft-licenseServer/appsettings.json
