# Raspberry Pi FEZ Dedicated Server Setup Guide

This guide sets up a Raspberry Pi (`aarch64`) to automatically host and hot-reload the self-contained `FezMultiplayerDedicatedServer-linux-arm64` binary whenever a new build is dropped into a Samba network share, alongside a web dashboard on port `8000` for viewing logs and CPU temperature.

---

## 1. Network Share Setup (Samba)

Install Samba and create a shared folder accessible from Windows/macOS:

```bash
sudo apt update
sudo apt install samba samba-common-bin -y
mkdir -p /home/admin/fez-server
chmod 777 /home/admin/fez-server
```

Open the Samba configuration file:

```bash
sudo nano /etc/samba/smb.conf
```

Add the following share definition to the bottom of the file:

```ini
[FezServerShare]
   path = /home/admin/fez-server
   writeable = yes
   browseable = yes
   public = yes
   create mask = 0777
   directory mask = 0777
   force user = admin
```

Restart Samba to apply the changes:

```bash
sudo systemctl restart smbd
```

---

## 2. Web Monitor & Log Viewer (`server.py`)

Create the Python web server script to serve files/logs from `/home/admin/fez-server` and stream live Raspberry Pi CPU temperatures via Server-Sent Events (`/stream`):

```bash
nano /home/admin/server.py
```

Paste the following code (uses `ThreadingTCPServer` so `/stream` does not block normal page/log requests):

```python
import http.server
import socketserver
import time
import argparse

PORT = 8000
parser = argparse.ArgumentParser()
parser.add_argument("-d", "--directory", type=str, required=True)
args = parser.parse_args()
DIRECTORY = args.directory

class LiveTempHandler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, directory=DIRECTORY, **kwargs)

    def do_GET(self):
        if self.path == '/':
            self.path = '/index.html'
            return http.server.SimpleHTTPRequestHandler.do_GET(self)

        # Handle the live temperature stream
        elif self.path == '/stream':
            self.send_response(200)
            self.send_header('Content-Type', 'text/event-stream')
            self.send_header('Cache-Control', 'no-cache')
            self.send_header('Connection', 'close')
            self.end_headers()

            while True:
                try:
                    # Read the Raspberry Pi's CPU temperature
                    with open('/sys/class/thermal/thermal_zone0/temp', 'r') as f:
                        temp_raw = f.read().strip()
                        temp_c = float(temp_raw) / 1000.0

                    # Format SSE message and send
                    self.wfile.write(f"data: {temp_c:.1f}\n\n".encode('utf-8'))
                    self.wfile.flush()
                    time.sleep(1)
                except (ConnectionResetError, BrokenPipeError):
                    break  # Client disconnected

def run_server():
    socketserver.ThreadingTCPServer.allow_reuse_address = True
    with socketserver.ThreadingTCPServer(("", PORT), LiveTempHandler) as httpd:
        print(f"Server started at http://localhost:{PORT}")
        httpd.serve_forever()

if __name__ == "__main__":
    run_server()
```

### Dashboard (`index.html`)
Because `server.py` redirects `/` to `/index.html`, make sure your `index.html` file is placed inside `/home/admin/fez-server/index.html` (see [`index.html`](./index.html) for the dashboard source).

---

## 3. Directory Watcher & Auto-Runner (`monitor_fez.sh`)

Install `inotify-tools` (no `.NET` or `mono` runtime is needed since the server binary is self-contained):

```bash
sudo apt install inotify-tools -y
```

Create the watcher script:

```bash
nano /home/admin/monitor_fez.sh
```

Paste the following script:

```bash
#!/bin/bash
TARGET_DIR="/home/admin/fez-server"
EXE_NAME="FezMultiplayerDedicatedServer-linux-arm64"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" &>/dev/null && pwd)"
cd "$TARGET_DIR"

function_start_server() {
    # Kill any previous running instances of the server to avoid conflicts
    pkill -f "$EXE_NAME"
    sleep 2
	
    # Ensure execute permissions are set after copying over Samba
    chmod +x "./$EXE_NAME"
	
    # Start the standalone server directly in the background
    "./$EXE_NAME" < /dev/null > "server_output_$(date +%Y%m%d_%H%M%S).log" 2>&1 &
}

if ! nc -z localhost 8000; then
    nohup python3 "$SCRIPT_DIR/server.py" --directory "$TARGET_DIR" > "$TARGET_DIR/server.log" 2>&1 &
fi

# 1. BOOT CHECK: Run the file immediately on system startup if it exists
if [ -f "$TARGET_DIR/$EXE_NAME" ]; then
    echo "Found existing server executable on boot. Launching..."
    function_start_server
fi

# 2. MONITOR LOOP: Watch for future drag-and-drop replacements
echo "Monitoring $TARGET_DIR for $EXE_NAME..."
while true; do
    # Wait until the file is closed after being completely written/dropped into the folder
    inotifywait -e close_write "$TARGET_DIR/$EXE_NAME"

    # Check if the specific file dropped was our target executable
    if [ -f "$TARGET_DIR/$EXE_NAME" ]; then
        echo "New server file detected! Stopping old instances and launching..."
        function_start_server
    fi
done
```

Make the script executable:

```bash
chmod +x /home/admin/monitor_fez.sh
```

---

## 4. Background Service (`systemd`)

Create a `systemd` service so the watcher and web dashboard start automatically when the Raspberry Pi boots:

```bash
sudo nano /etc/systemd/system/fez-monitor.service
```

Paste the following unit configuration:

```ini
[Unit]
Description=Fez Server Directory Monitor and Auto-Runner
After=network.target smbd.service

[Service]
Type=simple
User=admin
WorkingDirectory=/home/admin
ExecStart=/bin/bash /home/admin/monitor_fez.sh
Restart=always
RestartSec=5

[Install]
WantedBy=multi-user.target
```

Reload `systemd`, enable the service on boot, and start it now:

```bash
sudo systemctl daemon-reload
sudo systemctl enable fez-monitor.service
sudo systemctl start fez-monitor.service
```

---

## 5. Deployment Workflow

1. Run `BuildReleases.cmd` on your development machine to generate `FezMultiplayerDedicatedServer-linux-arm64`.
2. Open `\\pi-server\FezServerShare` from your PC and drag-and-drop `FezMultiplayerDedicatedServer-linux-arm64` into the folder.
3. The watcher service automatically applies `chmod +x`, stops any existing instance, and launches the updated binary.
4. View logs and live CPU temperature at `http://pi-server.local:8000`.
