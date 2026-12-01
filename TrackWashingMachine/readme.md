# Build
dotnet publish -c Release -o C:\publishTrackWashingMachine

# Copy to pi
scp -r "C:\publishTrackWashingMachine\." washpi2@<PI_IP>:/home/washpi2/TrackWashingMachine


chmod +x /home/pi/TrackWashingMachine/TrackWashingMachine

# Create log directories
mkdir -p /home/pi/TrackWashingMachine/Logs
mkdir -p /home/pi/TrackWashingMachine/PowerLogs


sudo nano /etc/systemd/system/laundry.service


sudo systemctl start avahi-daemon
sudo systemctl enable avahi-daemon
sudo systemctl status avahi-daemon

sudo systemctl status laundry

sudo journalctl -u laundry -f
