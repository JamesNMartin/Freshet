#!/usr/bin/env python3
"""Real Linux kernel WireGuard peer for interop tests. Needs no root: everything lives in a user+network namespace.

usage: wg_peer.py <server-private-b64> <client-public-b64> <psk-b64> [loss-percent] [delay-ms]
Prints "READY <ip> <port>" and exits when stdin closes.
"""
import base64, hashlib, os, select, socket, struct, subprocess, sys, threading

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


def serve(port, handler):
    for fam, addr in ((socket.AF_INET, "10.64.0.1"), (socket.AF_INET6, "fd00::1")):
        listener = socket.socket(fam, socket.SOCK_STREAM)
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind((addr, port))
        listener.listen(64)

        def loop(l=listener):
            while True:
                conn, _ = l.accept()
                threading.Thread(target=run, args=(handler, conn), daemon=True).start()
        threading.Thread(target=loop, daemon=True).start()


def run(handler, conn):
    try:
        with conn:
            handler(conn)
    except OSError:
        pass


def echo(conn):
    while chunk := conn.recv(65536):
        conn.sendall(chunk)


def source(conn):
    """Reads an 8 byte length, then sends that many bytes followed by their SHA-256."""
    left, digest, block = struct.unpack(">Q", conn.recv(8, socket.MSG_WAITALL))[0], hashlib.sha256(), os.urandom(1 << 16)
    while left:
        part = block[:min(left, len(block))]
        conn.sendall(part)
        digest.update(part)
        left -= len(part)
    conn.sendall(digest.digest())


def sink(conn):
    """Reads until the client shuts its side or the stated length arrives, then replies with the SHA-256."""
    left, digest = struct.unpack(">Q", conn.recv(8, socket.MSG_WAITALL))[0], hashlib.sha256()
    while left:
        chunk = conn.recv(min(left, 1 << 16))
        if not chunk:
            return
        digest.update(chunk)
        left -= len(chunk)
    conn.sendall(digest.digest())


def callback(conn):
    """Connects back to the client's listener, to prove inbound connections work."""
    port = struct.unpack(">H", conn.recv(2, socket.MSG_WAITALL))[0]
    with socket.create_connection(("10.64.0.2", port), 10) as back:
        back.sendall(b"hello from the kernel")
        back.shutdown(socket.SHUT_WR)
        conn.sendall(back.recv(100, socket.MSG_WAITALL))


def udp_echo():
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.bind(("10.64.0.1", 7))
    while True:
        s.sendto(*s.recvfrom(65536))


def dns():
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.bind(("10.64.0.1", 53))
    while True:
        q, who = s.recvfrom(1500)
        kind = struct.unpack(">H", q[-4:-2])[0]
        known = b"tracker" in q or (kind == 12 and b"\x0210\x07in-addr" in q)
        rdata = b"\x04peer\x07example\x00" if kind == 12 else socket.inet_aton("10.64.0.1") if kind == 1 else socket.inet_pton(socket.AF_INET6, "fd00::1")
        head = q[:2] + struct.pack(">HHHHH", 0x8180 if known else 0x8183, 1, int(known), 0, 0) + q[12:]
        s.sendto(head + (b"\xc0\x0c" + struct.pack(">HHIH", kind, 1, 60, len(rdata)) + rdata if known else b""), who)


serve(7, echo); serve(5001, source); serve(5002, sink); serve(5003, callback)
for target in (pump, udp_echo, dns):
    threading.Thread(target=target, daemon=True).start()
print("READY", host_ip, outer.getsockname()[1], flush=True)
sys.stdin.read()
