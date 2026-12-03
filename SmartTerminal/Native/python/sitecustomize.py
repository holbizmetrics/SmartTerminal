# Shipped with SmartTerminal (PRELIMINARY Python, 2026-12-03). Written and tested on the
# device by the SmartTerminal phone session chain (phone-claude 346f5f11, 2a0b7f52);
# received verbatim over the bus as message 2aa7d12f, seal intact. Unchanged below.
# sitecustomize.py — DNS shim for Cosmopolitan APE Python on Android.
# Cosmo libc's getaddrinfo fails (EAI_AGAIN) because /etc/resolv.conf is absent.
# UDP:53 to public DNS works fine, so we just query it directly.

import socket
import struct
import random
import os

_DNS_SERVERS = os.environ.get("SHIM_DNS", "8.8.8.8,1.1.1.1").split(",")
_TIMEOUT = float(os.environ.get("SHIM_DNS_TIMEOUT", "3.0"))
_cache = {}


def _encode_name(name):
    parts = name.encode("idna").split(b".")
    return b"".join(bytes([len(p)]) + p for p in parts) + b"\x00"


def _dns_a(name):
    if name in _cache:
        return _cache[name]
    tid = random.randint(0, 0xFFFF)
    header = struct.pack(">HHHHHH", tid, 0x0100, 1, 0, 0, 0)
    question = _encode_name(name) + struct.pack(">HH", 1, 1)
    query = header + question
    for server in _DNS_SERVERS:
        try:
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            s.settimeout(_TIMEOUT)
            s.sendto(query, (server.strip(), 53))
            resp, _ = s.recvfrom(4096)
            s.close()
            rid, flags, qdc, anc, nsc, arc = struct.unpack(">HHHHHH", resp[:12])
            if rid != tid or anc == 0:
                continue
            i = 12
            while resp[i] != 0:
                i += resp[i] + 1
            i += 1 + 4  # name terminator + qtype + qclass
            ips = []
            for _ in range(anc):
                if resp[i] & 0xC0:
                    i += 2
                else:
                    while resp[i] != 0:
                        i += resp[i] + 1
                    i += 1
                rtype, _rclass, _ttl, rdlen = struct.unpack(">HHIH", resp[i:i + 10])
                i += 10
                if rtype == 1 and rdlen == 4:
                    ips.append(".".join(str(b) for b in resp[i:i + 4]))
                i += rdlen
            if ips:
                _cache[name] = ips
                return ips
        except Exception:
            continue
    return []


def _is_ip(s):
    try:
        socket.inet_aton(s)
        return True
    except OSError:
        return False


_orig_getaddrinfo = socket.getaddrinfo


def _getaddrinfo(host, port, family=0, type=0, proto=0, flags=0):
    try:
        return _orig_getaddrinfo(host, port, family, type, proto, flags)
    except socket.gaierror:
        pass
    if host is None or _is_ip(host):
        return _orig_getaddrinfo(host, port, family, type, proto, flags)
    ips = _dns_a(host)
    if not ips:
        raise socket.gaierror(-3, "Try again (shim)")
    st = type or socket.SOCK_STREAM
    pr = proto or (6 if st == socket.SOCK_STREAM else 17)
    return [(socket.AF_INET, st, pr, "", (ip, port)) for ip in ips]


socket.getaddrinfo = _getaddrinfo

_orig_gethostbyname = socket.gethostbyname


def _gethostbyname(host):
    try:
        return _orig_gethostbyname(host)
    except socket.gaierror:
        ips = _dns_a(host)
        if ips:
            return ips[0]
        raise


socket.gethostbyname = _gethostbyname
