# The Microsoft OPC PLC simulator with the ten Line 3 tags that the bridge publishes.
# The tags are writable because LineDriver plays the PLC program and writes the changing values.
# The file goes next to the simulator (/app), so it can be named with a relative path:
# a path that starts with "/" gets rewritten by Git Bash on Windows.
FROM mcr.microsoft.com/iotedge/opc-plc:2.15.16
COPY line3.json /app/sim/
