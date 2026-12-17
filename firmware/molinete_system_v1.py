#!/usr/bin/python
#--------------------------------------
#  molinete_system_v1.py 
#  Author: Emiliano Melchiori
#  Date: 28/11/2024
#  OrangePI Zero3 access control system
#  based on GM65 bar code scanner, NexuPOS Jet 111 bar code scanner, 16x2 LCD i2c, API calls 

import serial
import LCDI2C
import threading
import queue
import time
import checklan
from requests import post, get, exceptions, Session
from datetime import datetime, date
import os
import uuid
import device_config as cfg
from evdev import InputDevice, categorize, ecodes, list_devices
import calendar
import platform
# import pdb
from os import makedirs
from os.path import exists, join
from json import dumps
import logging
import logging.handlers
import structlog
import sys
import random
import socketio as sio_client

# Optional: psutil for system metrics (graceful fallback if not available)
try:
    import psutil
    PSUTIL_AVAILABLE = True
except ImportError:
    PSUTIL_AVAILABLE = False

if "tango" in platform.node() or "baliza" in platform.node():
    import wiringpi
    print("importing wiringpi")
    GPIO_RESTART = 9 #PC15
    GPIO_RELAY_OUT = 10 #PC14
    GPIO_INPUT_1 = 13   #PC7
    workingdir = "/home/orangepi/"
else:
    from gpiozero import Button, DigitalInputDevice, OutputDevice
    print("importing gpiozero")
    rasp_button_restart = Button(4, pull_up=True) # PIN 7
    rasp_relay_out = OutputDevice(17) # PIN 11
    rasp_sensor_in = DigitalInputDevice(27) # PIN 11
    workingdir = "/home/pi/"

structlog.contextvars.bind_contextvars(
    device=platform.node(),
)

# Configure structlog
structlog.configure(
    processors=[
        structlog.contextvars.merge_contextvars, 
        structlog.processors.add_log_level,
        structlog.processors.TimeStamper(fmt="iso"),
        structlog.processors.JSONRenderer()
    ],
    logger_factory=structlog.stdlib.LoggerFactory(),
)

# Rotating log: an SD card must not fill up over a season (10 files x 5 MB).
os.makedirs(f"{workingdir}/logs", exist_ok=True)
_log_handler = logging.handlers.RotatingFileHandler(
    f"{workingdir}/logs/{platform.node()}.log", maxBytes=5 * 1024 * 1024, backupCount=10)
_log_handler.setFormatter(logging.Formatter("%(message)s"))
logging.basicConfig(handlers=[_log_handler], level=logging.INFO)

#disable unstructured log
logging.getLogger('asyncio').setLevel(logging.WARNING)

logger = structlog.get_logger()


# STATUS VARS
BLAN = False
BGM65 = False
# ORANGE PI ZERO 3 WIRING

# API, dashboard and keys come from /etc/molinete.env (see device.env.example)
DASHBOARD_URL = cfg.DASHBOARD_URL
DEVICE_NAME = platform.node()
HEALTH_REPORT_INTERVAL = 10  # seconds
COMMAND_POLL_INTERVAL = 5   # seconds

# threading_event = threading.Event()
# scancodes = {
# 	11:	u'0',
# 	2:	u'1',
# 	3:	u'2',
# 	4:	u'3',
# 	5:	u'4',
# 	6:	u'5',
# 	7:	u'6',
# 	8:	u'7',
# 	9:	u'8',
# 	10:	u'9'
# }

MAX_BARCODE_LEN = 128

scancodes = {
    2: u'1', 3: u'2', 4: u'3', 5: u'4', 6: u'5', 7: u'6', 8: u'7', 9: u'8',
    10: u'9', 11: u'0', 12: u'-', 13: u'=', 16: u'Q', 17: u'W', 18: u'E', 19: u'R',
    20: u'T', 21: u'Y', 22: u'U', 23: u'I', 24: u'O', 25: u'P', 26: u'[', 27: u']', 28: u'CRLF',
    30: u'A', 31: u'S', 32: u'D', 33: u'F', 34: u'G', 35: u'H', 36: u'J', 37: u'K', 38: u'L', 39: u';',
    40: u'"', 41: u'`', 43: u'\\', 44: u'Z', 45: u'X', 46: u'C', 47: u'V', 48: u'B', 49: u'N',
    50: u'M', 51: u',', 52: u'.', 53: u'/'
}

idev = None
sp = None

NOT_RECOGNIZED_KEY = u''
l1 = LCDI2C.LCD_LINE_1
l2 = LCDI2C.LCD_LINE_2

class PauseDeviceTOKEN:
    def __init__(self):
        self.is_paused = False

    def pauseDevice(self):
        self.is_paused = True

    def resumeDevice(self):
        self.is_paused = False


pauseDevice = PauseDeviceTOKEN()


class ScannerManager:
    """Manages USB scanner connection with auto-reconnect capability"""

    def __init__(self, code_queue, pause_token, lcd=None):
        self.code_queue = code_queue
        self.pause_token = pause_token
        self.lcd = lcd
        self.device = None
        self.device_path = None
        self.device_name = None
        self.reader_thread = None
        self.connected = False
        self.running = True

        # Stats for health reporting
        self.disconnect_count = 0
        self.reconnect_count = 0
        self.last_disconnect_time = None
        self.last_reconnect_time = None

        self._lock = threading.Lock()

    def detect_scanner(self):
        """Detect available scanner device"""
        found = (None, None)
        try:
            for path in list_devices():
                dev = None
                try:
                    dev = InputDevice(path)
                    if any(name in dev.name for name in [
                        "IMAGER 2D", "BF SCAN SCAN KEYBOARD", "NT USB Keyboard",
                        "TMS HIDKeyBoard", "ZKRFID R400", "BARCODE SCANNER"
                    ]):
                        found = (dev.path, dev.name)
                        break
                finally:
                    if dev is not None:
                        try:
                            dev.close()
                        except Exception:
                            pass
        except Exception as e:
            logger.warning("scanner_detect_error", error=str(e))
        return found

    def connect(self):
        """Connect to scanner device"""
        with self._lock:
            try:
                self.device_path, self.device_name = self.detect_scanner()
                if self.device_path is None:
                    logger.warning("scanner_not_found")
                    self.connected = False
                    return False

                self.device = InputDevice(self.device_path)
                self.connected = True
                logger.info("scanner_connected", path=self.device_path, name=self.device_name)
                return True
            except Exception as e:
                logger.error("scanner_connect_error", error=str(e))
                self.connected = False
                return False

    def disconnect(self):
        """Handle scanner disconnection"""
        with self._lock:
            self.connected = False
            self.disconnect_count += 1
            self.last_disconnect_time = datetime.now().isoformat()
            if self.device is not None:
                try:
                    self.device.close()
                except Exception:
                    pass
            self.device = None
            logger.warning("scanner_disconnected",
                          disconnect_count=self.disconnect_count,
                          device=self.device_name)

    def read_loop(self):
        """Read barcodes from scanner - runs in thread"""
        barcode = ''
        while self.running:
            if not self.connected or self.device is None:
                time.sleep(0.5)
                continue

            try:
                for event in self.device.read_loop():
                    if not self.running:
                        break
                    if self.pause_token.is_paused:
                        # Keys typed while a code is being processed are discarded, including
                        # the start of a code: never glue its tail onto the next scan.
                        barcode = ''
                        continue
                    if event.type == ecodes.EV_KEY:
                        eventdata = categorize(event)
                        if eventdata.keystate == 1:  # Keydown
                            scancode = eventdata.scancode
                            if scancode == 28:  # Enter
                                if barcode:
                                    try:
                                        self.code_queue.put_nowait(barcode)
                                    except queue.Full:
                                        pass
                                barcode = ''
                            else:
                                key = scancodes.get(scancode, NOT_RECOGNIZED_KEY)
                                if key and len(barcode) < MAX_BARCODE_LEN:
                                    barcode = barcode + key
            except OSError as e:
                # Device disconnected (typical USB disconnect error)
                logger.error("scanner_read_error", error=str(e), errno=e.errno)
                self.disconnect()
                barcode = ''
            except Exception as e:
                logger.error("scanner_unexpected_error", error=str(e))
                self.disconnect()
                barcode = ''

    def start_reader(self):
        """Start the barcode reader thread"""
        if self.reader_thread is None or not self.reader_thread.is_alive():
            self.reader_thread = threading.Thread(
                target=self.read_loop,
                daemon=True,
                name="ScannerReader"
            )
            self.reader_thread.start()
            logger.info("scanner_reader_started")

    def attempt_reconnect(self):
        """Attempt to reconnect to scanner"""
        if self.connected:
            return True

        logger.info("scanner_reconnect_attempt", attempt=self.reconnect_count + 1)

        if self.connect():
            self.reconnect_count += 1
            self.last_reconnect_time = datetime.now().isoformat()
            logger.info("scanner_reconnected",
                       reconnect_count=self.reconnect_count,
                       device=self.device_name)
            return True
        return False

    def get_status(self):
        """Get scanner status for health reporting"""
        return {
            "connected": self.connected,
            "device_name": self.device_name or "unknown",
            "device_path": self.device_path,
            "disconnect_count": self.disconnect_count,
            "reconnect_count": self.reconnect_count,
            "last_disconnect": self.last_disconnect_time,
            "last_reconnect": self.last_reconnect_time
        }

    def stop(self):
        """Stop the scanner manager"""
        self.running = False


# Global scanner manager (initialized in main)
scanner_manager = None

logger.info(
        "device_status",
        workingdir=workingdir,
        scancodes=scancodes,
        network_status="online",
)


def detectInputDevice():
    """
        From a list of input devices, select the one that matches the filter
    """
    devices = [InputDevice(path) for path in list_devices()]
    inputdev = None
    print(devices)
    for device in devices:
        print(device.name)
        if ("IMAGER 2D" in device.name) or \
            ("BF SCAN SCAN KEYBOARD" in device.name) or \
                ("NT USB Keyboard" in device.name) or \
                    ("TMS HIDKeyBoard" in device.name) or \
                        ("ZKRFID R400" in device.name):

            inputdev = device.path
            break
    return inputdev
    

def connectInputDevice(inputdev):
    try:           
        device = InputDevice(inputdev) # Replace with your device
    except Exception as e:
        print(e)
        return None
    else:
        print(device)
        print(device.capabilities())
        return device


def readBarCodes(device, q: queue, pause: PauseDeviceTOKEN):
    barcode = ''
    while True:
        try:
            for event in device.read_loop():
                if not pause.is_paused:
                    if event.type == ecodes.EV_KEY:
                        eventdata = categorize(event)
                        if eventdata.keystate == 1: # Keydown
                            scancode = eventdata.scancode
                            # print(scancode)
                            if scancode == 28: # Enter
                                q.put(barcode)
                                barcode = ''
                            else:
                                # key = scancodes.get(scancode, NOT_RECOGNIZED_KEY)
                                # if scancode > 48 and scancode < 128:
                                # key = str(scancode)
                                key = scancodes.get(scancode, NOT_RECOGNIZED_KEY)
                                barcode = barcode + key
                                # else: 
                                    # key = NOT_RECOGNIZED_KEY
                                    # print('unknown key, scancode=' + str(scancode))
        except Exception as e:
            print(e)
            idev = None
            exit()


def readPort(serialP, q:queue, pause: PauseDeviceTOKEN):
    """
        Serial port communication with GM65 barcode reader
    """
    print("Serial Port Opened")
    if not serialP.isOpen():
        print("Port is Closed")
        return

    data = ""
    while True:
        try:
            raw = serialP.read()
            if not raw:
                continue
            if pause.is_paused:
                data = ""
                if hasattr(serialP, 'reset_input_buffer'):
                    serialP.reset_input_buffer()
                continue
            ch = raw.decode('ascii', errors='ignore')
            if ch in ('\r', '\n'):
                if data:
                    try:
                        q.put_nowait(data)
                    except queue.Full:
                        pass
                    data = ""
            elif ch and len(data) < MAX_BARCODE_LEN:
                data += ch
        except Exception as e:
            logmessage('error', f'GM65 serial read error: {e}')
            data = ""
            time.sleep(0.5)


def initSerialPort():
    """
        Initiates serial port in OPIz3
        Serial port is UART5 in OPIz3.
    """
    serial_port = None
    try:
        serial_port = serial.Serial(
            port="/dev/ttyS5",
            timeout=None,
            baudrate=9600,
            bytesize=serial.EIGHTBITS,
            parity=serial.PARITY_NONE,
            stopbits=serial.STOPBITS_ONE
        )
        print("connected to: " + serial_port.portstr)
    except Exception as e:
        print(e)
    return serial_port

bGATEOPEN = False

def ISRSignal(iplatform, timeout=None):
    """
        Wait until the inductive sensor reports the arm turned (input goes LOW).
        Returns False when the person passed, True when the wait timed out.
        The timeout keeps a valid-but-unused unlock from letting the next person in for free.
    """
    timeout = cfg.UNLOCK_TIMEOUT_SECONDS if timeout is None else timeout
    deadline = time.monotonic() + timeout
    bwait4Hole = True
    while bwait4Hole:
        if iplatform == 1:
            bwait4Hole = wiringpi.digitalRead(GPIO_INPUT_1)
        else:
            bwait4Hole = rasp_sensor_in.pin.state
        if bwait4Hole and time.monotonic() >= deadline:
            logmessage('warning', f'UNLOCK TIMEOUT after {timeout}s: nobody passed, locking again')
            return True
        time.sleep(0.01)  # do not spin a CPU core at 100%
    return False


def initGPIO():
    """
        Initiates GPIO. Only for OrangePI Zero 3
        OPIz3 using GPIO 17 and 18 for relays and 19 for inductive sensors.
    """
    print("INIT GPIO")
    try:
        if "tango" in platform.node() or "baliza" in platform.node():
            print("init wiringpi")
            wiringpi.wiringPiSetup()
            wiringpi.pinMode(GPIO_RELAY_OUT, wiringpi.GPIO.OUTPUT)
            wiringpi.digitalWrite(GPIO_RELAY_OUT, wiringpi.GPIO.LOW)
            wiringpi.pinMode(GPIO_INPUT_1, wiringpi.GPIO.INPUT)
            wiringpi.pinMode(GPIO_RESTART, wiringpi.GPIO.INPUT)
            wiringpi.pullUpDnControl(GPIO_INPUT_1, wiringpi.GPIO.PUD_UP)
            wiringpi.pullUpDnControl(GPIO_RESTART, wiringpi.GPIO.PUD_UP)
    except Exception as e:
        print(e)


def enableGate():
    """
    Dissable COIL using relays. Iluminate GREEN light 
    Wait until signal from inductive sensor
    Enable COIL releasing relays. Iluminate RED light
    """
    if "tango" in platform.node() or "baliza" in platform.node() :
        print("Release RELAYS")
        logmessage('info', 'RELEASE RELAYS')
        wiringpi.digitalWrite(GPIO_RELAY_OUT, wiringpi.GPIO.HIGH)
        try:
            if "baliza" in platform.node() or "vehiculos" in platform.node():
                time.sleep(1)
                bHole = False
            else:
                bHole = ISRSignal(1)
            return not bHole
        finally:
            # Lock again in every case: passed, timed out, or interrupted by exception/signal.
            wiringpi.digitalWrite(GPIO_RELAY_OUT, wiringpi.GPIO.LOW)
            logmessage('info', 'ACTIVATE RELAYS')
    else:
        if "vehiculos" in platform.node():
            # raspberry box delay for commute from ON to OFF
            logmessage('info', 'RELEASE RELAYS')
            rasp_relay_out.on()
            try:
                time.sleep(1)
                return True
            finally:
                rasp_relay_out.off()
                logmessage('info', 'ACTIVATE RELAYS')
        else:
            print("release RELAY")
            logmessage('info', 'RELEASE RELAYS')
            rasp_relay_out.on()
            try:
                bHole = ISRSignal(0)
                return not bHole
            finally:
                rasp_relay_out.off()
                logmessage('info', 'ACTIVATE RELAYS')


def printSTATUS(lcd):
    lcd.lcd_string("LAN " + str(BLAN), l1)
    lcd.lcd_string("GM65 " + str(BGM65) + " JET: " + str(BJET), l2)
    time.sleep(5)
    lcd.lcd_string("MAC: ", l1)
    lcd.lcd_string(checklan.hexMAX, l2)
    time.sleep(5)
    lcd.lcd_string("IP: ", l1)
    lcd.lcd_string(checklan.ipADDRESS, l2)


API_FAILED = {'apistatus': False, 'code': False, 'm1': 'FALLA DE SISTEMA', 'm2': 'REINTENTANDO'}


def processResponse(response):
    result = response.get('result') or {}
    return {'apistatus': bool(response.get('success')) and bool(result),
            'code': result.get('isValid') is True,
            'm1': result.get('m1') or '', 'm2': result.get('m2') or ''}


def apicall(code, request_id):
    """
    Validate and burn a code. request_id identifies the scan: retries of the same scan reuse it,
    so the API answers a retry with the first result instead of "already used".
    Any failure returns apistatus False and the gate stays closed.
    """
    headers = cfg.api_headers()
    headers['X-Request-Id'] = request_id
    try:
        response = post(cfg.API_VALIDATE_URL, params={'code': code}, headers=headers,
                        timeout=cfg.API_TIMEOUT_SECONDS)
        if response.status_code == 200:
            return processResponse(response.json())
        logmessage('error', f'API answered HTTP {response.status_code}')
    except exceptions.Timeout:
        logmessage('error', 'API request timed out')
    except Exception as e:
        logmessage('error', f'API request failed: {e}')
    return dict(API_FAILED)

class _NullLCD:
    """No-op fallback when the I2C LCD cannot be initialized, so validation still works."""
    def lcd_init(self):
        pass
    def lcd_string(self, message, line):
        pass


BINITLCD = False
def initLCD():
    global BINITLCD
    try:
        lcd = LCDI2C.LCD()
        lcd.lcd_init()
        lcd.lcd_string("LCD INIT", l1)
        lcd.lcd_string(platform.node(), l2)
        logmessage('info', 'LCD INIT')
        time.sleep(2)
        BINITLCD = True
        return lcd
    except Exception as e:
        logmessage('critical', f'LCD DID NOT INIT: {e}')
        BINITLCD = False
        return _NullLCD()


class DailyTicketLog:
    """Appends scanned tickets to tickets_YYYY-MM-DD.txt, rotating at midnight and pruning old files."""
    MAX_DAYS = 14

    def __init__(self, directory):
        self.directory = directory
        self._current_day = None
        self._file = None
        self._ensure_open()

    def _prune_old(self):
        try:
            files = sorted(
                f for f in os.listdir(self.directory)
                if f.startswith('tickets_') and f.endswith('.txt')
            )
            for old in files[:-self.MAX_DAYS]:
                try:
                    os.remove(join(self.directory, old))
                except OSError:
                    pass
        except OSError:
            pass

    def _ensure_open(self):
        today = date.today().isoformat()
        if self._file is not None and self._current_day == today:
            return
        self.close()
        try:
            if not exists(self.directory):
                makedirs(self.directory, exist_ok=True)
            self._file = open(join(self.directory, f'tickets_{today}.txt'), 'a')
            self._current_day = today
            self._prune_old()
        except Exception as e:
            logmessage('critical', e)
            self._file = None

    def write(self, text):
        self._ensure_open()
        if self._file is not None:
            self._file.write(text)

    def flush(self):
        if self._file is not None:
            self._file.flush()

    def close(self):
        if self._file is not None:
            try:
                self._file.close()
            except Exception:
                pass
            self._file = None


def createFile():
    """Creates a midnight-rotating log file for read codes."""
    return DailyTicketLog(join(workingdir, 'tickets'))


def logmessage(level, message):
    """
    logs messages to file
    """
    log = getattr(logger, level)
    log(message)

def initInputDevice(queue):
    """
    """
    idev = detectInputDevice()
    if idev is not None:
        dev = connectInputDevice(idev)
        threading.Thread(target = readBarCodes, args = (dev, queue, pauseDevice, ), daemon = True).start()
        logmessage('info', 'INPUT DEVICE THREAD CREATED')
    return idev


def initSerialDevice(queue):
    """
    """
    sp = initSerialPort()
    if sp != None:
        threading.Thread(target = readPort, args = (sp, queue, pauseDevice, ) , daemon = True).start()
        BGM65 = True
        time.sleep(2)
    return sp

# ============================================
# Health Reporting & Remote Command System
# ============================================

SCANNER_WATCHDOG_INTERVAL = 5  # Check scanner every 5 seconds
SCANNER_RECONNECT_DELAY = 3    # Wait 3 seconds between reconnect attempts

def get_system_temperature():
    """Get CPU temperature (Raspberry Pi / Orange Pi)"""
    try:
        with open('/sys/class/thermal/thermal_zone0/temp', 'r') as f:
            temp = float(f.read()) / 1000.0
            return round(temp, 1)
    except:
        return None

def get_local_ip():
    """Get local IP address"""
    try:
        import socket
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.connect((checklan.target, 80))
            return s.getsockname()[0]
    except Exception:
        return getattr(checklan, 'ipADDRESS', 'unknown')

def get_device_health(display_ok=False):
    """Collect device health metrics"""
    global scanner_manager

    ip = get_local_ip()

    # Check server reachability
    try:
        server_ok, _ = checklan.checkLAN(checklan.target, 2)
    except:
        server_ok = False

    # Get scanner status from manager
    if scanner_manager:
        scanner_status = scanner_manager.get_status()
    else:
        scanner_status = {"connected": False, "device_name": "unknown"}

    health = {
        "device": DEVICE_NAME,
        "ip": ip,
        "timestamp": datetime.now().isoformat(),
        "network": {
            "connected": True,
            "server_reachable": server_ok,
            "ip_address": ip
        },
        "scanner": scanner_status,
        "display": {
            "connected": display_ok,
            "i2c_address": "0x27"
        },
        "system": {}
    }

    # System metrics (if psutil available)
    if PSUTIL_AVAILABLE:
        health["system"]["cpu_percent"] = psutil.cpu_percent(interval=0.1)
        health["system"]["memory_percent"] = psutil.virtual_memory().percent
        health["system"]["disk_percent"] = psutil.disk_usage('/').percent

    # Temperature
    temp = get_system_temperature()
    if temp:
        health["system"]["temperature"] = temp

    # Uptime
    try:
        with open('/proc/uptime', 'r') as f:
            uptime_seconds = float(f.read().split()[0])
            health["uptime_seconds"] = int(uptime_seconds)
    except:
        pass

    return health

def scanner_watchdog_thread(lcd=None):
    """Monitor scanner connection and auto-reconnect on disconnect"""
    global scanner_manager
    logger.info("scanner_watchdog_started", interval=SCANNER_WATCHDOG_INTERVAL)

    was_connected = False

    while True:
        try:
            if scanner_manager is None:
                time.sleep(SCANNER_WATCHDOG_INTERVAL)
                continue

            is_connected = scanner_manager.connected

            # Detect disconnection
            if was_connected and not is_connected:
                logger.warning("scanner_watchdog_detected_disconnect")
                if lcd:
                    lcd.lcd_string("PISTOLA", l1)
                    lcd.lcd_string("RECONECTANDO...", l2)

            # Attempt reconnection if disconnected
            if not is_connected:
                logger.info("scanner_watchdog_attempting_reconnect")
                time.sleep(SCANNER_RECONNECT_DELAY)  # Wait before retry

                if scanner_manager.attempt_reconnect():
                    if lcd:
                        lcd.lcd_string("PISTOLA", l1)
                        lcd.lcd_string("RECONECTADA OK", l2)
                    time.sleep(2)
                else:
                    if lcd:
                        lcd.lcd_string("PISTOLA", l1)
                        lcd.lcd_string("NO DETECTADA", l2)

            was_connected = scanner_manager.connected

        except Exception as e:
            logger.error("scanner_watchdog_error", error=str(e))

        time.sleep(SCANNER_WATCHDOG_INTERVAL)

def health_reporter_thread(interval=HEALTH_REPORT_INTERVAL, display_ok=False):
    """Background thread that reports health every N seconds via Socket.IO (HTTP fallback)"""
    logger.info("health_reporter_started", interval=interval)
    while True:
        try:
            health = get_device_health(display_ok=display_ok)
            if dashboard:
                dashboard.emit_health(health)
            else:
                post(f"{DASHBOARD_URL}/api/health", json=health, headers=cfg.dashboard_headers(), timeout=5)
            logger.info("health_reported", device=DEVICE_NAME,
                       cpu=health["system"].get("cpu_percent"),
                       scanner=health["scanner"].get("connected"))
        except Exception as e:
            logger.warning("health_report_failed", error=str(e))
        time.sleep(interval)

def execute_remote_command(command, lcd=None):
    """Execute a remote command received from dashboard"""
    logger.info("remote_command_received", command=command)

    if lcd:
        lcd.lcd_string(f"CMD: {command.upper()}", l1)

    if command == 'reboot':
        if lcd:
            lcd.lcd_string("REBOOTING...", l2)
        logger.info("remote_command_executing", command="reboot")
        time.sleep(2)
        os.system('reboot')
    elif command == 'shutdown':
        if lcd:
            lcd.lcd_string("SHUTTING DOWN", l2)
        logger.info("remote_command_executing", command="shutdown")
        time.sleep(2)
        os.system('systemctl poweroff')
    elif command == 'restart_service':
        if lcd:
            lcd.lcd_string("RESTARTING SVC", l2)
        logger.info("remote_command_executing", command="restart_service")
        time.sleep(2)
        os.system('systemctl restart molinete')
    elif command == 'lcd_init':
        if lcd:
            lcd.lcd_init()
            lcd.lcd_string("LCD REINIT", l2)
        logger.info("remote_command_executing", command="lcd_init")
    else:
        logger.warning("unknown_remote_command", command=command)

def command_poller_thread(interval=COMMAND_POLL_INTERVAL, lcd=None):
    """Background thread that polls for remote commands"""
    logger.info("command_poller_started", interval=interval)
    while True:
        try:
            resp = get(f"{DASHBOARD_URL}/api/commands/{DEVICE_NAME}", headers=cfg.dashboard_headers(), timeout=5)
            data = resp.json()
            cmd = data.get('command')
            if cmd:
                logger.info(f"command received {cmd}", interval=interval)
                execute_remote_command(cmd, lcd=lcd)
        except Exception as e:
            # Silent fail - server might be unreachable
            pass
        time.sleep(interval)


# ============================================
# Socket.IO Dashboard Connection
# ============================================

class DashboardConnection:
    """Manages Socket.IO connection to the dashboard server"""

    def __init__(self, url, device_name, ip, lcd=None):
        self.url = url
        self.device_name = device_name
        self.ip = ip
        self.lcd = lcd
        self.sio = sio_client.Client(
            reconnection=True,
            reconnection_delay=5,
            reconnection_delay_max=30,
            logger=False,
        )
        self._setup_events()

    def _setup_events(self):
        @self.sio.on('connect', namespace='/devices')
        def on_connect():
            logger.info("dashboard_ws_connected")
            self.sio.emit('register',
                         {'device': self.device_name, 'ip': self.ip},
                         namespace='/devices')

        @self.sio.on('command', namespace='/devices')
        def on_command(data):
            cmd = data.get('command')
            if cmd:
                logger.info("command_via_socketio", command=cmd)
                execute_remote_command(cmd, lcd=self.lcd)

        @self.sio.on('disconnect', namespace='/devices')
        def on_disconnect():
            logger.warning("dashboard_ws_disconnected")

    def connect(self):
        delay = 5
        while True:
            try:
                self.sio.connect(self.url, namespaces=['/devices'],
                                transports=['websocket', 'polling'],
                                auth={'key': cfg.DASHBOARD_DEVICE_KEY})
                return
            except Exception as e:
                logger.warning("dashboard_ws_connect_failed", error=str(e), retry_in=delay)
                time.sleep(delay)
                delay = min(delay * 2, 30)

    def emit_health(self, health_data):
        if self.sio.connected:
            self.sio.emit('health', health_data, namespace='/devices')
        else:
            # Fallback to HTTP
            try:
                post(f"{self.url}/api/health", json=health_data, headers=cfg.dashboard_headers(), timeout=5)
            except Exception:
                pass

    def emit_status(self, status):
        if self.sio.connected:
            self.sio.emit('status_change',
                         {'device': self.device_name, 'status': status},
                         namespace='/devices')

    def emit_pistol(self, pistol):
        if self.sio.connected:
            self.sio.emit('pistol_change',
                         {'device': self.device_name, 'pistol': pistol},
                         namespace='/devices')

# Global dashboard connection (initialized in main)
dashboard = None


def main():
    """
        Main function
    """
    global scanner_manager, dashboard

    lcd = initLCD()
    if lcd is not None:
        logmessage('info', 'LCD init')
    fhandler = createFile()

    # Retry LAN connection until successful
    BLAN = False
    ip = None
    lan_attempt = 0
    while not BLAN:
        lan_attempt += 1
        lcd.lcd_string("CONECTANDO RED", l1)
        lcd.lcd_string(f"INTENTO {lan_attempt}...", l2)
        logmessage('info', f'LAN connect attempt {lan_attempt}')
        BLAN, ip = checklan.checkLAN(checklan.target, checklan.timeout)
        if BLAN:
            lcd.lcd_string("RED OK", l1)
            lcd.lcd_string(ip, l2)
            logmessage('info', f'LAN DETECTED {ip}')
            time.sleep(2)
        else:
            lcd.lcd_string("SIN RED", l1)
            lcd.lcd_string("REINTENTANDO...", l2)
            logmessage('error', f'LAN NOT DETECTED attempt {lan_attempt}')
            time.sleep(5)

    initGPIO()

    # Initialize scanner manager with auto-reconnect
    jet111q = queue.Queue(maxsize=1)
    scanner_manager = ScannerManager(jet111q, pauseDevice, lcd)

    if scanner_manager.connect():
        lcd.lcd_string("PISTOLA OK", l2)
        logmessage('info', f"SCANNER CONNECTED: {scanner_manager.device_name}")
    else:
        lcd.lcd_string("PISTOLA OFF", l2)
        logmessage('error', "SCANNER NOT FOUND")
    time.sleep(1)

    # Start scanner reader thread
    scanner_manager.start_reader()

    # Start scanner watchdog (monitors and auto-reconnects)
    threading.Thread(
        target=scanner_watchdog_thread,
        args=(lcd,),
        daemon=True,
        name="ScannerWatchdog"
    ).start()

    # Initialize Socket.IO connection to dashboard
    dashboard = DashboardConnection(DASHBOARD_URL, DEVICE_NAME, ip, lcd)
    threading.Thread(target=dashboard.connect, daemon=True, name="DashboardWS").start()

    # Start health reporter thread (uses Socket.IO with HTTP fallback)
    threading.Thread(
        target=health_reporter_thread,
        args=(HEALTH_REPORT_INTERVAL, lcd is not None),
        daemon=True,
        name="HealthReporter"
    ).start()

    # Start command poller thread (HTTP fallback - commands arrive via Socket.IO primarily)
    # Increased interval since Socket.IO delivers commands instantly
    COMMAND_POLL_FALLBACK_INTERVAL = 30
    threading.Thread(
        target=command_poller_thread,
        args=(COMMAND_POLL_FALLBACK_INTERVAL, lcd),
        daemon=True,
        name="CommandPoller"
    ).start()

    logger.info("all_threads_started",
               health_interval=HEALTH_REPORT_INTERVAL,
               command_poll_fallback_interval=COMMAND_POLL_FALLBACK_INTERVAL,
               watchdog_interval=SCANNER_WATCHDOG_INTERVAL)

    # Initialize serial scanner (GM65) for Orange Pi devices
    sp = None
    gm65q = None
    if "raspi" not in platform.node() and "vehiculo" not in platform.node():
        gm65q = queue.Queue(maxsize=1)
        sp = initSerialDevice(gm65q)

    code = None
    request_id = None
    FAILURE_COUNT = 5
    idle_shown = None

    while True:
        gm65data = None
        jet111data = None
        marked = False

        # Check hardware restart button
        brestart = 1
        if "tango" in platform.node() or "baliza" in platform.node():
            brestart = wiringpi.digitalRead(GPIO_RESTART)
        else:
            brestart = rasp_button_restart.pin.state

        if brestart == 0:
            lcd.lcd_string("REINICIANDO", l1)
            lcd.lcd_string("YA VOLVEMOS", l2)
            logmessage('critical', 'RESTART REQUIRED BY BUTTON')
            if fhandler is not None:
                fhandler.close()
            scanner_manager.stop()
            exit()

        # Read from serial scanner (GM65)
        if code is None and sp is not None and gm65q is not None:
            if not gm65q.empty():
                gm65data = gm65q.get()
                if gm65data:
                    logmessage('info', f'gm65: {gm65data}')
                    code = gm65data

        # Read from USB scanner (managed by ScannerManager)
        if code is None and not jet111q.empty():
            jet111data = jet111q.get()
            if jet111data:
                logmessage('info', f'scanner: {jet111data}')
                code = jet111data

        # Process scanned code
        bfinalize_job = False
        if code is not None:
            idle_shown = None
            pauseDevice.pauseDevice()
            if request_id is None:
                request_id = uuid.uuid4().hex   # new scan; kept while retrying it
            result = apicall(code, request_id)
            logmessage('info', dumps(result))

            if result['apistatus'] == True:
                lcd.lcd_string(result['m1'], l1)
                lcd.lcd_string(result['m2'], l2)
                if result['code'] == False:
                    logmessage('error', f"{code} {result['m1']} {result['m2']}")
                    time.sleep(3)
                else:
                    logmessage('info', f"{code} {result['m1']} {result['m2']}")
                    if dashboard:
                        dashboard.emit_status('unlocked')
                    marked = enableGate()
                    if dashboard:
                        dashboard.emit_status('locked')
                    if marked:
                        logmessage('info', f'{code} marked')
                ticket_string = f'code: {code}, status:{result["code"]}, timestamp: {datetime.now()}, burned: {result["apistatus"]} \n'
                bfinalize_job = True
                FAILURE_COUNT = 5  # Reset failure count on success
            else:
                logmessage('critical', 'FALLA DE SISTEMA - REINTENTANDO')
                lcd.lcd_string("FALLA DE SISTEMA", l1)
                lcd.lcd_string("REINTENTANDO", l2)
                FAILURE_COUNT -= 1
                ticket_string = f'code: {code}, status: api failed, timestamp: {datetime.now()} \n'
                if FAILURE_COUNT == 0:
                    logmessage('critical', 'FALLA PERMANENTE - INFORME PROBLEMA')
                    lcd.lcd_string("FALLA PERMANENTE", l1)
                    lcd.lcd_string("INFORME PROBLEMA", l2)
                    time.sleep(3)
                    ticket_string = f'code: {code}, status: api failed permanent, timestamp: {datetime.now()} \n'
                    bfinalize_job = True
                    FAILURE_COUNT = 5  # Reset for next code
                else:
                    # Brief backoff so a 1-3 s replica/VIP failover doesn't burn all retries in <200 ms.
                    time.sleep(0.5)

            if bfinalize_job:
                code = None
                request_id = None
                pauseDevice.resumeDevice()
            if fhandler is not None:
                fhandler.write(ticket_string)
                fhandler.flush()
        else:
            # Idle state - redraw only when entering idle or when the idle banner changes.
            if scanner_manager.connected:
                banner = cfg.idle_text()
                if idle_shown != banner:
                    lcd.lcd_string(banner, l1)
                    lcd.lcd_string("NUEVO INGRESO", l2)
                    idle_shown = banner
            else:
                idle_shown = None
            # Watchdog thread handles "DESCONECTADA" display; avoid 100% CPU busy-loop.
            time.sleep(0.05)
            

if __name__ == '__main__':
    main()
