// src/clitest/wstest.c
// Tests for gd_ws_connect against a small WebSocket server on loopback that
// plays termita's /tunnel: it echoes frames or refuses with an HTTP status.
#include "../cli/ws.h"
#include <ws2tcpip.h>
#include <wincrypt.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int nfail = 0;
#define WCHECK(cond, msg) do { if (!(cond)) { nfail++; printf("  FAIL: %s\n", msg); } } while (0)

#define ECHO_SIZE (4 * 1024 * 1024)
#define FRAME_MAX 70000

typedef struct {
	SOCKET ls;
	int status;			/* 101: echo; anything else: refuse with it */
	int bye;			/* close as soon as the tunnel opens */
	char request[2048];
} SERVER;

static int read_all(SOCKET s, void* buf, int n)
{
	return n == 0 || recv(s, (char*)buf, n, MSG_WAITALL) == n;
}

static int write_all(SOCKET s, const void* buf, int n)
{
	return send(s, (const char*)buf, n, 0) == n;
}

/* Sec-WebSocket-Accept for the key in the request */
static void accept_key(const char* request, char* out, DWORD cap)
{
	char text[128] = "";
	const char* k = strstr(request, "Sec-WebSocket-Key: ");
	if (k)
		sscanf_s(k + 19, "%60s", text, (unsigned)sizeof text);
	strcat_s(text, sizeof text, "258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
	HCRYPTPROV prov = 0;
	HCRYPTHASH hash = 0;
	BYTE sha[20];
	DWORD n = sizeof sha;
	CryptAcquireContextA(&prov, NULL, NULL, PROV_RSA_FULL, CRYPT_VERIFYCONTEXT);
	CryptCreateHash(prov, CALG_SHA1, 0, 0, &hash);
	CryptHashData(hash, (BYTE*)text, (DWORD)strlen(text), 0);
	CryptGetHashParam(hash, HP_HASHVAL, sha, &n, 0);
	CryptDestroyHash(hash);
	CryptReleaseContext(prov, 0);
	CryptBinaryToStringA(sha, n, CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, out, &cap);
}

/* read one client frame (masked) and send it back; 0 once the tunnel closes */
static int echo_frame(SOCKET s, unsigned char* data)
{
	unsigned char h[2], ext[8], mask[4], out[10];
	if (!read_all(s, h, 2))
		return 0;
	unsigned long long n = h[1] & 0x7f;
	int extlen = n == 126 ? 2 : n == 127 ? 8 : 0;
	if (!read_all(s, ext, extlen))
		return 0;
	if (extlen)
		n = 0;
	for (int i = 0; i < extlen; i++)
		n = n << 8 | ext[i];
	if (n > FRAME_MAX || !read_all(s, mask, 4) || !read_all(s, data, (int)n))
		return 0;
	for (unsigned i = 0; i < n; i++)
		data[i] ^= mask[i % 4];

	/* the length must use the shortest form, or WinHTTP drops the connection */
	int lenlen = n < 126 ? 0 : n < 65536 ? 2 : 8;
	out[0] = h[0];
	out[1] = (unsigned char)(lenlen == 0 ? n : lenlen == 2 ? 126 : 127);
	for (int i = 0; i < lenlen; i++)
		out[2 + i] = (unsigned char)(n >> 8 * (lenlen - 1 - i));
	return write_all(s, out, 2 + lenlen) && write_all(s, data, (int)n) && (h[0] & 0x0f) != 8;
}

static DWORD WINAPI serve(LPVOID param)
{
	SERVER* v = (SERVER*)param;
	SOCKET s = accept(v->ls, NULL, NULL);
	int n = 0, k;
	while (!strstr(v->request, "\r\n\r\n") &&
		(k = recv(s, v->request + n, (int)sizeof v->request - 1 - n, 0)) > 0)
		n += k;

	char key[64] = "", reply[512];
	if (v->status == 101) {
		accept_key(v->request, key, sizeof key);
		sprintf_s(reply, sizeof reply, "HTTP/1.1 101 Switching Protocols\r\n"
			"Upgrade: websocket\r\nConnection: Upgrade\r\n"
			"Sec-WebSocket-Accept: %s\r\n\r\n", key);
	}
	else
		sprintf_s(reply, sizeof reply, "HTTP/1.1 %d No\r\nContent-Length: 0\r\n"
			"Connection: close\r\n\r\n", v->status);
	write_all(s, reply, (int)strlen(reply));

	if (v->status == 101 && v->bye)
		write_all(s, "\x88\x00", 2);
	else if (v->status == 101) {
		unsigned char* data = malloc(FRAME_MAX);
		while (data && echo_frame(s, data))
			;
		free(data);
	}
	closesocket(s);
	return 0;
}

/* start v and fill url with its address; returns its thread */
static HANDLE start(SERVER* v, char* url, size_t cap)
{
	struct sockaddr_in a;
	int len = sizeof a;
	memset(&a, 0, sizeof a);
	a.sin_family = AF_INET;
	a.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
	v->ls = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
	bind(v->ls, (struct sockaddr*)&a, sizeof a);
	listen(v->ls, 1);
	getsockname(v->ls, (struct sockaddr*)&a, &len);
	sprintf_s(url, cap, "ws://127.0.0.1:%d/tunnel", ntohs(a.sin_port));
	return CreateThread(NULL, 0, serve, v, 0, NULL);
}

static void stop(SERVER* v, HANDLE thread, const char* msg)
{
	WCHECK(WaitForSingleObject(thread, 5000) == WAIT_OBJECT_0, msg);
	CloseHandle(thread);
	closesocket(v->ls);
}

static DWORD WINAPI send_pattern(LPVOID param)
{
	SOCKET s = *(SOCKET*)param;
	unsigned char b[10007];
	for (int sent = 0, n; sent < ECHO_SIZE; sent += n) {
		n = min((int)sizeof b, ECHO_SIZE - sent);
		for (int i = 0; i < n; i++)
			b[i] = (unsigned char)((sent + i) * 31 >> 3);
		if (!write_all(s, b, n))
			break;
	}
	return 0;
}

static void test_url(void)
{
	char u[128];
	WCHECK(gd_ws_url("wss://t.corp/tunnel", "node1", 22, u, sizeof u) == 0 &&
		strcmp(u, "https://t.corp/tunnel?host=node1&port=22") == 0, "wss -> https");
	WCHECK(gd_ws_url("ws://t:3000/tunnel", "n", 2222, u, sizeof u) == 0 &&
		strcmp(u, "http://t:3000/tunnel?host=n&port=2222") == 0, "ws -> http");
	WCHECK(gd_ws_url("wss://t/tunnel?a=b", "n", 22, u, sizeof u) == 0 &&
		strcmp(u, "https://t/tunnel?a=b&host=n&port=22") == 0, "existing query kept");
	WCHECK(gd_ws_url("ws://t/x", "a&b:c", 22, u, sizeof u) == 0 &&
		strcmp(u, "http://t/x?host=a%26b%3Ac&port=22") == 0, "host is encoded");
	WCHECK(gd_ws_url("https://t/tunnel", "n", 22, u, sizeof u) == -1, "https rejected");
	WCHECK(gd_ws_url("", "n", 22, u, sizeof u) == -1, "empty rejected");
	WCHECK(gd_ws_url("wss://t/tunnel", "node1", 22, u, 20) == -1, "too long rejected");
}

static void test_echo(void)
{
	SERVER v = { INVALID_SOCKET, 101, 0, "" };
	char url[64], err[256] = "";
	HANDLE t = start(&v, url, sizeof url);
	SOCKET s = gd_ws_connect(url, "node1", 22, err, sizeof err);
	WCHECK(s != INVALID_SOCKET, "tunnel opens");
	WCHECK(strncmp(v.request, "GET /tunnel?host=node1&port=22 HTTP/1.1", 39) == 0,
		"asks for the host and port");
	if (s != INVALID_SOCKET) {
		/* both directions at once, as an SFTP transfer with its acks */
		DWORD ms = 20000;
		setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&ms, sizeof ms);
		HANDLE w = CreateThread(NULL, 0, send_pattern, &s, 0, NULL);
		unsigned char b[8192];
		int got = 0, bad = 0, n;
		while (got < ECHO_SIZE && (n = recv(s, (char*)b, sizeof b, 0)) > 0) {
			for (int i = 0; i < n; i++)
				bad += b[i] != (unsigned char)((got + i) * 31 >> 3);
			got += n;
		}
		WCHECK(got == ECHO_SIZE, "every byte comes back");
		WCHECK(bad == 0, "bytes come back intact and in order");
		closesocket(s);
		WaitForSingleObject(w, 5000);
		CloseHandle(w);
	}
	stop(&v, t, "closing the socket closes the tunnel");
}

static void test_refused(int status, const char* reason)
{
	SERVER v = { INVALID_SOCKET, status, 0, "" };
	char url[64], err[256] = "";
	HANDLE t = start(&v, url, sizeof url);
	WCHECK(gd_ws_connect(url, "node1", 22, err, sizeof err) == INVALID_SOCKET, "refused");
	WCHECK(strstr(err, reason) != NULL, err);
	stop(&v, t, "refused request ends");
}

static void test_server_closes(void)
{
	SERVER v = { INVALID_SOCKET, 101, 1, "" };
	char url[64], err[256] = "", b[16];
	HANDLE t = start(&v, url, sizeof url);
	SOCKET s = gd_ws_connect(url, "node1", 22, err, sizeof err);
	WCHECK(s != INVALID_SOCKET, "tunnel opens before closing");
	if (s != INVALID_SOCKET) {
		DWORD ms = 5000;
		setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&ms, sizeof ms);
		WCHECK(recv(s, b, sizeof b, 0) == 0, "tunnel closed -> end of connection");
		closesocket(s);
	}
	stop(&v, t, "closed tunnel ends");

	/* nobody listens there any more */
	WCHECK(gd_ws_connect(url, "node1", 22, err, sizeof err) == INVALID_SOCKET &&
		strstr(err, "WinHTTP error") != NULL, "termita down -> reason");
}

int run_ws_tests(void)
{
	printf("gd_ws_connect...\n");
	nfail = 0;

	WSADATA wsa;
	if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
		printf("  FAIL: WSAStartup\n");
		return 1;
	}
	test_url();
	test_echo();
	test_refused(403, "TUNNEL_TARGETS");
	test_refused(502, "could not reach");
	test_refused(200, "no tunnel");
	test_server_closes();
	WSACleanup();
	printf("  %d failures\n", nfail);
	return nfail;
}
