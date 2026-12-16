// src/cli/net.c
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include "net.h"
#include <ws2tcpip.h>
#include <stdio.h>
#include <string.h>

/* Address family of the last successful connect, tried first next time.
 * "localhost" resolves to [::1] before 127.0.0.1, and on Windows a refused
 * connect costs 2 s, so against an IPv4-only listener (ssh -L or a tunnel on
 * 127.0.0.1) every pooled connection would pay it again -- 8 s for a pool of
 * 4, out of the 15 s WinFsp gives net use. */
static volatile long g_family = AF_UNSPEC;

/* connect to one resolved address; INVALID_SOCKET if it fails */
static SOCKET connect_one(const struct addrinfo* ai)
{
	SOCKET sock = socket(ai->ai_family, ai->ai_socktype, ai->ai_protocol);
	if (sock == INVALID_SOCKET)
		return INVALID_SOCKET;
	if (connect(sock, ai->ai_addr, (int)ai->ai_addrlen) != 0) {
		closesocket(sock);
		return INVALID_SOCKET;
	}
	/* ask the OS to probe idle connections, so a peer that vanished
	 * without a FIN/RST eventually surfaces as a socket error rather
	 * than a silently dead connection */
	int on = 1;
	setsockopt(sock, SOL_SOCKET, SO_KEEPALIVE,
		(const char*)&on, sizeof on);
	return sock;
}

SOCKET gd_tcp_connect(const char* host, int port)
{
	if (!host)
		return INVALID_SOCKET;

	char portstr[16];
	snprintf(portstr, sizeof portstr, "%d", port);

	struct addrinfo hints;
	memset(&hints, 0, sizeof hints);
	hints.ai_family = AF_UNSPEC;        /* IPv4 or IPv6 */
	hints.ai_socktype = SOCK_STREAM;
	hints.ai_protocol = IPPROTO_TCP;

	struct addrinfo* res = NULL;
	if (getaddrinfo(host, portstr, &hints, &res) != 0 || !res)
		return INVALID_SOCKET;

	/* the family that worked last time first, then the rest in resolver order */
	long first = g_family;
	SOCKET sock = INVALID_SOCKET;
	for (int pass = 0; pass < 2 && sock == INVALID_SOCKET; pass++) {
		for (struct addrinfo* ai = res; ai; ai = ai->ai_next) {
			if ((ai->ai_family == first) != (pass == 0))
				continue;
			sock = connect_one(ai);
			if (sock != INVALID_SOCKET) {
				InterlockedExchange(&g_family, ai->ai_family);
				break;                  /* connected */
			}
		}
	}

	freeaddrinfo(res);
	return sock;
}
