https://www.armbian.com/orange-pi-zero-3/

# Habilitar I2C3 / UART5
orangepi-config --> system --> hardware

# INSTALL
apt update
python3-serial
python3-evdev
python3-smbus
python3-dev
python3-setuptools
python3-requests
python3-structlog
swig
pip install python-socketio[client] websocket-client
Ir a /usr/src/wiringOP-Python
sudo su
python3 generate-bindings.py > bindings.i
python3 setup.py install

# I2C3
i2cdetect -y 3

# Configuration
Keys and URLs live in /etc/molinete.env, never in the repository:
  sudo install -m 600 firmware/device.env.example /etc/molinete.env
  sudo nano /etc/molinete.env        # API_KEY, DASHBOARD_DEVICE_KEY
The LAN check targets the API host unless LAN_CHECK_HOST is set.

# Which program runs
run_molinete.sh starts molinete_system_v1.py (Orange Pi "tango*" and Raspberry Pi).
v2 (dual scanner) and v2b are not started by the service.

# Tests (on a PC, hardware is stubbed)
python3 -m pytest firmware/tests
