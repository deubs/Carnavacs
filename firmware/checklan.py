#!/usr/bin/python
#--------------------------------------
#  checklan.py
#  Author: Emiliano Melchiori
#  Date: 12/12/2024

import socket
import uuid

from device_config import LAN_CHECK_HOST, LAN_CHECK_PORT

target = LAN_CHECK_HOST
port = LAN_CHECK_PORT
timeout = 10
hexMAX = hex(uuid.getnode())
ipADDRESS = 'unknown'


def checkLAN(trgt: str, tout: int):
    """Open a TCP connection to trgt on the API port. Returns (reachable, local_ip)."""
    global ipADDRESS
    try:
        with socket.create_connection((trgt, port), tout) as s:
            ipADDRESS = s.getsockname()[0]
        return True, ipADDRESS
    except OSError as e:
        print(f"LAN check to {trgt} failed: {e}")
        return False, ipADDRESS


if __name__ == '__main__':
    print("LAN IS OK:", checkLAN(target, timeout))
