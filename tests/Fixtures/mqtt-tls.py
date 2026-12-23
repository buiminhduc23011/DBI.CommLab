"""One connection from the TLS-only MQTT fixture to an isolated plaintext loopback broker."""
import selectors
import socket
import ssl
import sys

context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain("cert.pem", "key.pem")
with socket.socket() as listener:
    listener.settimeout(15)
    listener.bind(("127.0.0.1", 0))
    listener.listen(1)
    print(listener.getsockname()[1], flush=True)
    client, _ = listener.accept()
    with client:
        client.settimeout(10)
        try:
            downstream = context.wrap_socket(client, server_side=True)
        except ssl.SSLError:
            print("rejected", flush=True)
            sys.exit(0)
        with downstream, socket.create_connection(("127.0.0.1", int(sys.argv[1])), timeout=10) as upstream:
            with selectors.DefaultSelector() as poll:
                poll.register(downstream, selectors.EVENT_READ, upstream)
                poll.register(upstream, selectors.EVENT_READ, downstream)
                while ready := poll.select(10):
                    for key, _ in ready:
                        while True:
                            data = key.fileobj.recv(65536)
                            if not data:
                                sys.exit(0)
                            key.data.sendall(data)
                            if key.fileobj is upstream or not downstream.pending():
                                break
