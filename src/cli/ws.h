// src/cli/ws.h
#pragma once
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>

/* Write to out the http(s) form of the request for host:port through tunnel, a
 * ws:// or wss:// URL: wss://termita/tunnel -> https://termita/tunnel?host=H&port=P
 * (WinHTTP does not parse the ws schemes). Returns 0, or -1 if tunnel is not a
 * ws URL or the result does not fit in cap. Pure. */
int gd_ws_url(const char* tunnel, const char* host, int port, char* out, size_t cap);

/* Connect to host:port through termita's /tunnel WebSocket, for networks where
 * only HTTPS gets out. Same contract as gd_tcp_connect: returns a connected
 * blocking SOCKET owned by the caller (closing it closes the tunnel), or
 * INVALID_SOCKET with the reason in err. termita only relays bytes: the SSH
 * session on the socket is end to end with the host. */
SOCKET gd_ws_connect(const char* tunnel, const char* host, int port,
	char* err, size_t errlen);
