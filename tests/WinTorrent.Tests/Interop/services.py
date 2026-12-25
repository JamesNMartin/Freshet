"""What the test peers offer inside the tunnel, on 10.64.0.1 and fd00::1: echo, download, upload, a call back, and DNS."""
import hashlib, os, socket, struct, threading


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


def start():
    serve(7, echo); serve(5001, source); serve(5002, sink); serve(5003, callback)
    for target in (udp_echo, dns):
        threading.Thread(target=target, daemon=True).start()
