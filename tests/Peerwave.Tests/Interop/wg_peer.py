#!/usr/bin/env python3
"""Real Linux kernel WireGuard peer for interop tests. Needs no root: everything lives in a user+network namespace.

usage: wg_peer.py <server-private-b64> <client-public-b64> <psk-b64> [loss-percent] [delay-ms]
Prints "READY <ip> <port>" and exits when stdin closes.
"""
import base64, os, select, socket, struct, subprocess, sys, threading

import services

priv, peer, psk = (base64.b64decode(a) for a in sys.argv[1:4])
loss = float(sys.argv[4]) if len(sys.argv) > 4 else 0
delay = float(sys.argv[5]) if len(sys.argv) > 5 else 0
WG_PORT = 51820

# The outer socket belongs to the normal namespace; the kernel's socket will belong to the private one.
outer = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
outer.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8 << 20)
outer.bind(("0.0.0.0", 0))
probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
probe.connect(("192.0.2.1", 9))
host_ip = probe.getsockname()[0]
uid, gid = os.getuid(), os.getgid()

os.unshare(os.CLONE_NEWUSER | os.CLONE_NEWNET)
open("/proc/self/setgroups", "w").write("deny")
open("/proc/self/uid_map", "w").write(f"0 {uid} 1")
open("/proc/self/gid_map", "w").write(f"0 {gid} 1")


def sh(cmd):
    subprocess.run(cmd, shell=True, check=True)


def attr(kind, data, nested=False):
    raw = struct.pack("HH", 4 + len(data), kind | (0x8000 if nested else 0)) + data
    return raw + b"\0" * (-len(raw) % 4)


def genl(sock, family, command, version, payload):
    body = struct.pack("BBH", command, version, 0) + payload
    sock.send(struct.pack("IHHII", 16 + len(body), family, 5, 1, 0) + body)
    reply = sock.recv(65536)
    if struct.unpack_from("H", reply, 4)[0] == 2:
        code = struct.unpack_from("i", reply, 16)[0]
        if code:
            raise OSError(-code, os.strerror(-code))
        return b""
    data = reply[20:]
    sock.recv(65536)  # trailing ack
    return data


sh("ip link set lo up && ip link add wg0 type wireguard")
nl = socket.socket(socket.AF_NETLINK, socket.SOCK_RAW, 16)
nl.bind((0, 0))
data = genl(nl, 16, 3, 1, attr(2, b"wireguard\0"))
family = None
while data:
    size, kind = struct.unpack_from("HH", data)
    if kind == 1:
        family = struct.unpack_from("H", data, 4)[0]
    data = data[(size + 3) & ~3:]


def allowed(fam, address, bits):
    return attr(0, attr(1, struct.pack("H", fam)) + attr(2, address) + attr(3, struct.pack("B", bits)), True)


ips = allowed(socket.AF_INET, socket.inet_aton("10.64.0.2"), 32) + \
    allowed(socket.AF_INET6, socket.inet_pton(socket.AF_INET6, "fd00::2"), 128)
one = attr(0, attr(1, peer) + attr(2, psk) + attr(9, ips, True), True)
genl(nl, family, 1, 1, attr(2, b"wg0\0") + attr(3, priv) + attr(6, struct.pack("H", WG_PORT)) + attr(8, one, True))
sh("ip addr add 10.64.0.1/24 dev wg0 && ip -6 addr add fd00::1/64 dev wg0 nodad && ip link set wg0 mtu 1380 up")
if loss or delay:
    sh(f"tc qdisc add dev wg0 root netem limit 20000 loss {loss}% delay {delay}ms")

inner = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
inner.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8 << 20)
inner.connect(("127.0.0.1", WG_PORT))


def pump():
    import random
    client = None
    while True:
        for s in select.select([outer, inner], [], [])[0]:
            if s is outer:
                packet, client = outer.recvfrom(65536)
                if loss and len(packet) > 200 and random.random() * 100 < loss:
                    continue
                inner.send(packet)
            elif client:
                try:
                    outer.sendto(inner.recv(65536), client)
                except OSError:
                    pass


services.start()
threading.Thread(target=pump, daemon=True).start()
print("READY", host_ip, outer.getsockname()[1], flush=True)
sys.stdin.read()
