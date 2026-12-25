#!/usr/bin/env python3
"""A real OpenVPN server for interop tests. Needs no root: it runs in a user+network namespace.

usage: ovpn_peer.py <json>   {"proto": "udp|tcp", "tls": "none|auth|crypt|crypt-v2", "cert": bool, "loss": percent, "server": [lines], "client": [lines]}
Prints "READY <base64 of the client file>" and exits when stdin closes. The user name is "tester", the password "correct horse".
OpenVPN comes from PATH, or from ~/.cache/wintorrent-tests/ovpn/root if its packages were unpacked there.
"""
import atexit, base64, json, os, random, select, shutil, socket, subprocess, sys, tempfile, threading, time

import services

options = json.loads(sys.argv[1])
tcp, loss = options.get("proto") == "tcp", options.get("loss", 0)
tls, cert = options.get("tls", "none"), options.get("cert", False)

unpacked = os.path.expanduser("~/.cache/wintorrent-tests/ovpn/root")
binary, env = shutil.which("openvpn"), dict(os.environ)
if not binary and os.path.exists(unpacked + "/usr/sbin/openvpn"):
    binary = unpacked + "/usr/sbin/openvpn"
    env["LD_LIBRARY_PATH"] = f"{unpacked}/usr/lib/x86_64-linux-gnu:{unpacked}/lib/x86_64-linux-gnu"
if not binary:
    sys.exit("OpenVPN is not available")

outer = socket.socket(socket.AF_INET, socket.SOCK_STREAM if tcp else socket.SOCK_DGRAM)
outer.bind(("0.0.0.0", 0))
if tcp:
    outer.listen(8)
else:
    outer.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8 << 20)
probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
probe.connect(("192.0.2.1", 9))
host, port = probe.getsockname()[0], outer.getsockname()[1]

folder = tempfile.mkdtemp(prefix="wt-ovpn")
atexit.register(shutil.rmtree, folder, True)
os.chdir(folder)


def run(*command):
    subprocess.run(command, check=True, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def read(name):
    with open(name) as f:
        return f.read()


def issue(name, usage, common=None):
    with open(name + ".ext", "w") as f:
        f.write(f"extendedKeyUsage={usage}\nkeyUsage=digitalSignature,keyEncipherment\n")
    run("openssl", "req", "-new", "-newkey", "rsa:2048", "-nodes", "-keyout", name + ".key", "-out", name + ".csr", "-subj", "/CN=" + (common or name))
    run("openssl", "x509", "-req", "-in", name + ".csr", "-CA", "ca.crt", "-CAkey", "ca.key", "-CAcreateserial", "-days", "30", "-extfile", name + ".ext", "-out", name + ".crt")


for ca in ("ca", "other"):
    run("openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", ca + ".key", "-out", ca + ".crt", "-days", "30", "-subj", "/CN=Test authority " + ca)
issue("server", options.get("usage", "serverAuth"), "vpn1.example")
issue("client", "clientAuth")

server = ["dev tun0", "dev-type tun", "topology subnet", "server 10.64.0.0 255.255.255.0", "server-ipv6 fd00::/64", "local 127.0.0.1", "port 1194",
          "proto " + ("tcp-server" if tcp else "udp"), "ca ca.crt", "cert server.crt", "key server.key", "dh none", "disable-dco", "verb 4", "keepalive 2 20",
          'push "dhcp-option DNS 10.64.0.1"', "script-security 2", "auth-user-pass-verify ./check via-file", "sndbuf 4194304", "rcvbuf 4194304"]
client = ["client", "dev tun", "proto " + ("tcp" if tcp else "udp"), f"remote {host} {port}", "remote-cert-tls server", "auth-user-pass", "up /never/run"]
trusted = read(options.get("trust", "ca") + ".crt")
inline = f"<ca>\n{trusted}</ca>\n"
if cert:
    inline += f"<cert>\n{read('client.crt')}</cert>\n<key>\n{read('client.key')}</key>\n"
else:
    server.append("verify-client-cert none")
if tls in ("auth", "crypt"):
    run(binary, "--genkey", "secret", "shared.key")
    server.append("tls-auth shared.key 0" if tls == "auth" else "tls-crypt shared.key")
    inline += f"<tls-{tls}>\n{read('shared.key')}</tls-{tls}>\n" + ("key-direction 1\n" if tls == "auth" else "")
elif tls == "crypt-v2":
    run(binary, "--genkey", "tls-crypt-v2-server", "v2.key")
    run(binary, "--tls-crypt-v2", "v2.key", "--genkey", "tls-crypt-v2-client", "v2client.key")
    server.append("tls-crypt-v2 v2.key")
    inline += f"<tls-crypt-v2>\n{read('v2client.key')}</tls-crypt-v2>\n"
with open("check", "w") as f:
    f.write('#!/bin/sh\n[ "$(cat "$1")" = "$(printf \'tester\\ncorrect horse\')" ]\n')
os.chmod("check", 0o755)
with open("server.conf", "w") as f:
    f.write("\n".join(server + options.get("server", [])) + "\n")

uid, gid = os.getuid(), os.getgid()
os.unshare(os.CLONE_NEWUSER | os.CLONE_NEWNET)
open("/proc/self/setgroups", "w").write("deny")
open("/proc/self/uid_map", "w").write(f"0 {uid} 1")
open("/proc/self/gid_map", "w").write(f"0 {gid} 1")
subprocess.run("ip link set lo up", shell=True, check=True)

log = open("server.log", "w+")
process = subprocess.Popen([binary, "--config", "server.conf"], stdout=log, stderr=log, env=env, stdin=subprocess.DEVNULL)
atexit.register(process.kill)
for _ in range(100):
    text = read("server.log")
    if "Initialization Sequence Completed" in text:
        break
    if process.poll() is not None:
        sys.exit(text[-1500:])
    time.sleep(0.1)
else:
    sys.exit(text[-1500:])


def relay_udp():
    inner = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    inner.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8 << 20)
    inner.connect(("127.0.0.1", 1194))
    caller = None
    while True:
        for s in select.select([outer, inner], [], [])[0]:
            try:
                if s is outer:
                    packet, now = outer.recvfrom(65536)
                    if now != caller:  # a new connection needs a new address, or the server takes it for the old one
                        inner.close()
                        inner = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                        inner.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8 << 20)
                        inner.connect(("127.0.0.1", 1194))
                        caller = now
                    if random.random() * 100 >= loss:
                        inner.send(packet)
                    if now != caller:
                        break
                elif caller and random.random() * 100 >= loss:
                    outer.sendto(inner.recv(65536), caller)
                else:
                    inner.recv(65536)
            except (OSError, ValueError):
                break


def relay_tcp():
    while True:
        conn, _ = outer.accept()
        inner = socket.create_connection(("127.0.0.1", 1194))
        for a, b in ((conn, inner), (inner, conn)):
            threading.Thread(target=copy, args=(a, b), daemon=True).start()


def copy(a, b):
    try:
        while chunk := a.recv(65536):
            b.sendall(chunk)
    except OSError:
        pass
    for s in (a, b):
        try:
            s.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass


services.start()
threading.Thread(target=relay_tcp if tcp else relay_udp, daemon=True).start()
print("READY", base64.b64encode(("\n".join(client + options.get("client", [])) + "\n" + inline).encode()).decode(), flush=True)
for line in sys.stdin:  # "log" asks for what the server wrote; the end of input stops everything
    if line.strip() == "log":
        print(base64.b64encode(read("server.log").encode()).decode(), flush=True)
