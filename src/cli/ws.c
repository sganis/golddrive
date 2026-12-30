// src/cli/ws.c
#include "ws.h"
#include <ws2tcpip.h>
#include <winhttp.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define WS_URL_MAX		2048
#define WS_BUFFER		65536

/* One tunnel. libssh2 needs a real socket to select() on and WinHTTP does not
 * expose its own, so the caller gets one end of a loopback pair and two threads
 * copy between the other end (sock) and the WebSocket. */
typedef struct {
	HINTERNET session;
	HINTERNET connection;
	HINTERNET ws;
	SOCKET sock;
} WSPIPE;

int gd_ws_url(const char* tunnel, const char* host, int port, char* out, size_t cap)
{
	if (!tunnel || !host || !out)
		return -1;
	if (_strnicmp(tunnel, "ws://", 5) != 0 && _strnicmp(tunnel, "wss://", 6) != 0)
		return -1;

	/* percent-encode the host */
	char h[1024];
	size_t n = 0;
	for (const unsigned char* p = (const unsigned char*)host; *p; p++) {
		if (n + 4 > sizeof h)
			return -1;
		int plain = (*p >= 'a' && *p <= 'z') || (*p >= 'A' && *p <= 'Z') ||
			(*p >= '0' && *p <= '9') || strchr("-._~", *p) != NULL;
		n += (size_t)snprintf(h + n, sizeof h - n, plain ? "%c" : "%%%02X", *p);
	}
	h[n] = '\0';

	/* "ws" -> "http": what follows is "://..." or "s://..." */
	int len = snprintf(out, cap, "http%s%chost=%s&port=%d",
		tunnel + 2, strchr(tunnel, '?') ? '&' : '?', h, port);
	return len > 0 && (size_t)len < cap ? 0 : -1;
}

static const char* refusal(DWORD status)
{
	switch (status) {
	case 403: return "termita does not allow this host, it is not in its TUNNEL_TARGETS";
	case 407: return "the proxy did not accept the Windows credentials";
	case 502: return "termita could not reach this host";
	case 503: return "termita is at its connection limit";
	case 200: /* a termita without /tunnel answers with its web page */
	case 404: return "there is no tunnel at this address";
	default:  return "unexpected answer from the tunnel";
	}
}

static void pipe_free(WSPIPE* p)
{
	if (p->ws) WinHttpCloseHandle(p->ws);
	if (p->connection) WinHttpCloseHandle(p->connection);
	if (p->session) WinHttpCloseHandle(p->session);
	if (p->sock != INVALID_SOCKET) closesocket(p->sock);
	free(p);
}

/* open the WebSocket; returns 0, or -1 with the reason in err */
static int ws_open(WSPIPE* p, const char* url, char* err, size_t errlen)
{
	wchar_t wurl[WS_URL_MAX], host[256];
	URL_COMPONENTS u;
	memset(&u, 0, sizeof u);
	u.dwStructSize = sizeof u;
	u.lpszHostName = host;
	u.dwHostNameLength = _countof(host);
	u.dwUrlPathLength = (DWORD)-1;	/* points into wurl: path and query */
	if (!MultiByteToWideChar(CP_UTF8, 0, url, -1, wurl, _countof(wurl)) ||
		!WinHttpCrackUrl(wurl, 0, 0, &u)) {
		snprintf(err, errlen, "invalid tunnel address");
		return -1;
	}

	/* the Windows proxy settings, with the user's own credentials */
	HINTERNET request = NULL;
	DWORD status = 0, size = sizeof status;
	p->session = WinHttpOpen(L"Golddrive", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
		WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
	if (p->session) {
		/* termita gives the host 15 s to answer before its 502 */
		WinHttpSetTimeouts(p->session, 10000, 10000, 30000, 20000);
		p->connection = WinHttpConnect(p->session, host, u.nPort, 0);
	}
	if (p->connection)
		request = WinHttpOpenRequest(p->connection, L"GET", u.lpszUrlPath,
			NULL, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES,
			u.nScheme == INTERNET_SCHEME_HTTPS ? WINHTTP_FLAG_SECURE : 0);

	if (request &&
		WinHttpSetOption(request, WINHTTP_OPTION_UPGRADE_TO_WEB_SOCKET, NULL, 0) &&
		WinHttpSendRequest(request, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
			WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
		WinHttpReceiveResponse(request, NULL) &&
		WinHttpQueryHeaders(request,
			WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
			WINHTTP_HEADER_NAME_BY_INDEX, &status, &size, WINHTTP_NO_HEADER_INDEX) &&
		status == HTTP_STATUS_SWITCH_PROTOCOLS)
		p->ws = WinHttpWebSocketCompleteUpgrade(request, 0);

	if (!p->ws) {
		if (status && status != HTTP_STATUS_SWITCH_PROTOCOLS)
			snprintf(err, errlen, "%s [HTTP %lu]", refusal(status), status);
		else
			snprintf(err, errlen, "cannot open the tunnel [WinHTTP error %lu]",
				GetLastError());
	}
	if (request)
		WinHttpCloseHandle(request);
	return p->ws ? 0 : -1;
}

/* two connected loopback sockets; returns 0, or -1 */
static int socket_pair(SOCKET* a, SOCKET* b)
{
	struct sockaddr_in addr, mine, peer;
	int len = sizeof addr;
	memset(&addr, 0, sizeof addr);
	addr.sin_family = AF_INET;
	addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);

	*a = *b = INVALID_SOCKET;
	SOCKET ls = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
	SOCKET c = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
	if (ls != INVALID_SOCKET && c != INVALID_SOCKET &&
		bind(ls, (struct sockaddr*)&addr, sizeof addr) == 0 &&
		getsockname(ls, (struct sockaddr*)&addr, &len) == 0 &&
		listen(ls, SOMAXCONN) == 0 &&
		connect(c, (struct sockaddr*)&addr, sizeof addr) == 0 &&
		(len = sizeof mine, getsockname(c, (struct sockaddr*)&mine, &len)) == 0) {
		/* any local process can connect to the port while it listens: take
		 * only our own connection */
		SOCKET s;
		while (len = sizeof peer,
			(s = accept(ls, (struct sockaddr*)&peer, &len)) != INVALID_SOCKET) {
			if (peer.sin_port == mine.sin_port) {
				*a = c;
				*b = s;
				break;
			}
			closesocket(s);
		}
	}
	if (ls != INVALID_SOCKET)
		closesocket(ls);
	if (*a == INVALID_SOCKET) {
		if (c != INVALID_SOCKET)
			closesocket(c);
		return -1;
	}
	int on = 1;
	setsockopt(*a, IPPROTO_TCP, TCP_NODELAY, (const char*)&on, sizeof on);
	setsockopt(*b, IPPROTO_TCP, TCP_NODELAY, (const char*)&on, sizeof on);
	return 0;
}

/* golddrive -> termita */
static DWORD WINAPI pump_up(LPVOID param)
{
	WSPIPE* p = (WSPIPE*)param;
	char buf[WS_BUFFER];
	int n;
	while ((n = recv(p->sock, buf, sizeof buf, 0)) > 0) {
		if (WinHttpWebSocketSend(p->ws,
			WINHTTP_WEB_SOCKET_BINARY_MESSAGE_BUFFER_TYPE, buf, (DWORD)n) != NO_ERROR)
			break;
	}
	/* termita answers with its own close, which ends pump_down */
	WinHttpWebSocketShutdown(p->ws, WINHTTP_WEB_SOCKET_SUCCESS_CLOSE_STATUS, NULL, 0);
	return 0;
}

/* termita -> golddrive; starts pump_up, outlives it and frees the pipe */
static DWORD WINAPI pump_down(LPVOID param)
{
	WSPIPE* p = (WSPIPE*)param;
	char buf[WS_BUFFER];
	DWORD n;
	WINHTTP_WEB_SOCKET_BUFFER_TYPE type;
	HANDLE up = CreateThread(NULL, 0, pump_up, p, 0, NULL);

	while (up && WinHttpWebSocketReceive(p->ws, buf, sizeof buf, &n, &type) == NO_ERROR &&
		type != WINHTTP_WEB_SOCKET_CLOSE_BUFFER_TYPE) {
		DWORD sent = 0;
		while (sent < n) {
			int k = send(p->sock, buf + sent, (int)(n - sent), 0);
			if (k <= 0)
				break;
			sent += (DWORD)k;
		}
		if (sent < n)
			break;
	}
	/* golddrive reads the end of the connection, and pump_up stops waiting */
	shutdown(p->sock, SD_BOTH);
	if (up) {
		WaitForSingleObject(up, INFINITE);
		CloseHandle(up);
	}
	pipe_free(p);
	return 0;
}

SOCKET gd_ws_connect(const char* tunnel, const char* host, int port,
	char* err, size_t errlen)
{
	char url[WS_URL_MAX];
	if (gd_ws_url(tunnel, host, port, url, sizeof url) != 0) {
		snprintf(err, errlen, "the tunnel must be a ws:// or wss:// address");
		return INVALID_SOCKET;
	}

	WSPIPE* p = (WSPIPE*)calloc(1, sizeof *p);
	if (!p) {
		snprintf(err, errlen, "out of memory");
		return INVALID_SOCKET;
	}
	p->sock = INVALID_SOCKET;
	if (ws_open(p, url, err, errlen) != 0) {
		pipe_free(p);
		return INVALID_SOCKET;
	}

	SOCKET sock;
	HANDLE down = NULL;
	if (socket_pair(&sock, &p->sock) == 0)
		down = CreateThread(NULL, 0, pump_down, p, 0, NULL);
	if (!down) {
		snprintf(err, errlen, "cannot start the tunnel");
		if (sock != INVALID_SOCKET)
			closesocket(sock);
		pipe_free(p);
		return INVALID_SOCKET;
	}
	CloseHandle(down);
	return sock;
}
