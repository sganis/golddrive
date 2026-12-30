// src/cli/config.h
#pragma once
#ifndef _WIN64
#pragma warning(disable: 4244 4142)
#endif
#pragma warning(disable: 4099)
#pragma warning(disable: 4324) /* structure padded due to alignment (WinFsp) */
#pragma warning(disable: 4201) /* nameless struct/union (WinFsp) */
#pragma warning(disable: 4245) /* signed/unsigned mismatch (FUSE_OPT_KEY) */

#include <stdio.h>
#include <fcntl.h>
#include <libssh2.h>
#include <libssh2_sftp.h>
#include <winfsp/winfsp.h>
#include <fuse.h>
#include "parse.h"	/* gd_link: intrusive node embedded in GDHANDLE */

#define BUFFER_SIZE						65536
#define COMMAND_SIZE					1024
#define CACHE_INODE_TTL					24 * 3600 * 1000 /* 24hs in millisecs */
#define CACHE_STAT_TTL					20 * 1000 /* millisecs */

/* reconnect retry policy (full-jitter exponential backoff) */
#define GD_RECONNECT_MAX				5
#define GD_RECONNECT_BASE_MS			200
#define GD_RECONNECT_CAP_MS				5000

/* libssh2 session timeout (-o timeout=SECONDS). Bounds every blocking call so
 * a black-holed socket surfaces an error instead of parking a thread forever.
 * Must exceed the slowest legitimate SFTP round trip. */
#define GD_TIMEOUT_DEFAULT				30
#define GD_TIMEOUT_MIN					5
#define GD_TIMEOUT_MAX					600

/* logging */
#define ERROR							0
#define WARN							1
#define INFO							2
#define DEBUG							3
#define LOGLEVEL						ERROR

extern size_t g_sftp_calls;
extern char* g_logfile;
extern char* g_logurl;

/* file system supports fuse_stat_ex */
#define FSP_FUSE_CAP_STAT_EX            (1 << 23)
/* from FreeBSD */
#define FSP_FUSE_UF_HIDDEN              0x00008000
#define FSP_FUSE_UF_READONLY            0x00001000
#define FSP_FUSE_UF_SYSTEM              0x00000080
#define FSP_FUSE_UF_ARCHIVE             0x00000800

#define ERROR_LEN MAXERRORLENGTH
#define O_ACCMODE						0x0003
#define AT_FDCWD                        -2
#define AT_SYMLINK_NOFOLLOW             2

#ifdef _WIN64
#define PLATFORM_BITS 64
#else
#define PLATFORM_BITS 32
#endif

#define log_message(level, format, ...) {								\
	int _log_tid = GetCurrentThreadId();								\
	printf("%zd: %zd: %-6d: %s: %-15s:%3d: ",							\
		g_sftp_calls, time_mu(), _log_tid, level, __func__, __LINE__);	\
	printf(format, __VA_ARGS__);										\
	fflush(stdout);														\
}
#define log_debug(format, ...)  log_message("DEBUG", format, __VA_ARGS__)
#define log_info(format, ...)   log_message("INFO ", format, __VA_ARGS__)
#define log_warn(format, ...)   log_message("WARN ", format, __VA_ARGS__)
#define log_error(format, ...)  log_message("ERROR", format, __VA_ARGS__)

#if LOGLEVEL < DEBUG
#undef log_debug
#define log_debug(format, ...) {}
#endif
#if LOGLEVEL < INFO
#undef log_info
#define log_info(format, ...) {}
#endif
#if LOGLEVEL < WARN
#undef log_warn
#define log_warn(format, ...) {}
#endif

typedef struct GDCONFIG {
	char* remote;
	char* service;
	char *host;
	char *locuser;
	char *user;
	char *pkey;
	char *drive;
	char *json;
	char* args;
	char* tunnel;					/* termita URL (ws:// or wss://), NULL: direct */
	char* logfile;
	char* audit;
	char* usageurl;
	char *home;
	char* root;
	char* cipher;
	int has_root;
	int keeplink;
	char *mountpoint;
	char letter;
	int port;
	unsigned buffer;
	unsigned local_uid;
	unsigned remote_uid;
	int connections;				/* SSH connection-pool size (-o connections=N) */
	int timeout;					/* session timeout secs (-o timeout=N) */
} GDCONFIG;

extern GDCONFIG g_conf;

/* SSH Status Codes (returned by libssh2_ssh_last_error()) */
static const char * ssh_errors[] = {
	"SSH_OK",
	"SSH_SOCKET_NONE",
	"SSH_BANNER_RECV",
	"SSH_BANNER_SEND",
	"SSH_INVALID_MAC",
	"SSH_KEX_FAILURE",
	"SSH_ALLOC",
	"SSH_SOCKET_SEND",
	"SSH_KEY_EXCHANGE_FAILURE",
	"SSH_TIMEOUT",
	"SSH_HOSTKEY_INIT",
	"SSH_HOSTKEY_SIGN",
	"SSH_DECRYPT",
	"SSH_SOCKET_DISCONNECT",
	"SSH_PROTO",
	"SSH_PASSWORD_EXPIRED",
	"SSH_FILE",
	"SSH_METHOD_NONE",
	"SSH_AUTHENTICATION_FAILED",
	"SSH_PUBLICKEY_UNVERIFIED",
	"SSH_CHANNEL_OUTOFORDER",
	"SSH_CHANNEL_FAILURE",
	"SSH_CHANNEL_REQUEST_DENIED",
	"SSH_CHANNEL_UNKNOWN",
	"SSH_CHANNEL_WINDOW_EXCEEDED",
	"SSH_CHANNEL_PACKET_EXCEEDED",
	"SSH_CHANNEL_CLOSED",
	"SSH_CHANNEL_EOF_SENT",
	"SSH_SCP_PROTOCOL",
	"SSH_ZLIB",
	"SSH_SOCKET_TIMEOUT",
	"SSH_SFTP_PROTOCOL",
	"SSH_REQUEST_DENIED",
	"SSH_METHOD_NOT_SUPPORTED",
	"SSH_INVAL",
	"SSH_INVALID_POLL_TYPE",
	"SSH_PUBLICKEY_PROTOCOL",
	"SSH_EAGAIN",
	"SSH_BUFFER_TOO_SMALL",
	"SSH_BAD_USE",
	"SSH_COMPRESS",
	"SSH_OUT_OF_BOUNDARY",
	"SSH_AGENT_PROTOCOL",
	"SSH_SOCKET_RECV",
	"SSH_ENCRYPT",
	"SSH_BAD_SOCKET",
	"SSH_KNOWN_HOSTS",
	"SSH_CHANNEL_WINDOW_FULL",
	"SSH_UNKNOWN"
};

/* SFTP Status Codes (returned by libssh2_sftp_last_error()) */
static const char *sftp_errors[] = {
	"SFTP_OK",
	"SFTP_EOF",
	"SFTP_NO_SUCH_FILE",
	"SFTP_PERMISSION_DENIED",
	"SFTP_FAILURE",
	"SFTP_BAD_MESSAGE",
	"SFTP_NO_CONNECTION",
	"SFTP_CONNECTION_LOST",
	"SFTP_OP_UNSUPPORTED",
	"SFTP_INVALID_HANDLE",
	"SFTP_NO_SUCH_PATH",
	"SFTP_FILE_ALREADY_EXISTS",
	"SFTP_WRITE_PROTECT",
	"SFTP_NO_MEDIA",
	"SFTP_NO_SPACE_ON_FILESYSTEM",
	"SFTP_QUOTA_EXCEEDED",
	"SFTP_UNKNOWN_PRINCIPAL",
	"SFTP_LOCK_CONFLICT",
	"SFTP_DIR_NOT_EMPTY",
	"SFTP_NOT_A_DIRECTORY",
	"SFTP_INVALID_FILENAME",
	"SFTP_LINK_LOOP",
	"SFTP_UNKNOWN"
};

/* macros */
#define fi_dirbit                       (0x8000000000000000ULL)
#define fi_fh(fi, MASK)                 ((fi)->fh & (MASK))
#define fi_setfh(fi, FH, MASK)          ((fi)->fh = (intptr_t)(FH) | (MASK))
#define fi_fd(fi)                       (fi_fh(fi, fi_dirbit) ? \
										gd_dirfd((GDDIR *)(intptr_t)fi_fh(fi, ~fi_dirbit)) : \
										(intptr_t)fi_fh(fi, ~fi_dirbit))
#define fi_setfd(fi, fd)                (fi_setfh(fi, fd, 0))
#define fi_dirp(fi)                     ((GDDIR *)(intptr_t)fi_fh(fi, ~fi_dirbit))
#define fi_setdirp(fi, dirp)            (fi_setfh(fi, dirp, fi_dirbit))
#define concat_path(s1, s2, s)			(sizeof s > (unsigned)snprintf(s, sizeof s, "%s%s", s1, s2))
#define error()						    ((errno = map_error(rc)) == 0 ? 0 : -1)
#define error0()						((errno = map_error(rc)) == 0 ? 0 : 0)
#define realpath(n)						\
	if (g_conf.has_root) { 				\
		char full ## n[MAX_PATH];		\
		if (!concat_path(g_conf.root, n, full ## n)) \
			return -ENAMETOOLONG;       \
		n = full ## n;					\
	}

#define gd_error(path) {													\
    rc = get_ssh_error(g_ssh);												\
	/* skip errors 2, 3 */                                                  \
	if (rc < 2 || rc > 3) {                                                 \
		const char* msg = rc < 0 ? ssh_errors[-rc] : sftp_errors[rc];		\
		gd_log("ERROR: %s[%d] [rc=%d, %s], path, %s\n",					\
			 __func__, __LINE__, rc, msg, path);	                        \
	}                                                                       \
}

/* count the number of threads in this app */
/* n is the -o ThreadCount=n arg, c is number of cores */
int gd_threads(int n, int c);

typedef struct GDSSH {
	int rc;							/* return code from the last ssh/sftp call */
	int thread;						/* key, thread id that owns this struct */
	SOCKET socket;					/* socket id */
	LIBSSH2_SESSION *ssh;			/* ssh session struct */
	LIBSSH2_SFTP* sftp;				/* sftp session struct */
	LIBSSH2_CHANNEL* channel;		/* channel for commands */
	SRWLOCK lock;					/* serializes use of this connection */
	volatile long generation;		/* bumped by every successful gd_reconnect */
	gd_link* handles;				/* live-handle list head, guarded by lock */
} GDSSH;

typedef struct GDHANDLE {
	gd_link link;					/* MUST be first: registry list node */
	LIBSSH2_SFTP_HANDLE* file_handle;	/* remote file handle */
	LIBSSH2_SFTP_HANDLE* dir_handle;	/* remote dir handle */
	struct GDSSH* conn;				/* connection that owns the handle (affinity) */
	int dir;						/* is directory */
	int flags;						/* open flags */
	int mode;						/* open mode */
	char path[MAX_PATH];			/* file full path */
	long size;
	int stale;						/* reopen failed; ops fail with EIO */
	unsigned long long written_end;	/* highest offset+len written, for reopen */
} GDHANDLE;

struct GDDIRENT {
	struct fuse_stat d_stat;		/* file stats */
	char d_name[FILENAME_MAX];		/* file name */
	int dir;						/* is directory */
	int hidden;						/* is hidden */
};

typedef struct GDDIR {
	GDHANDLE *handle;				/* file handle */
	struct GDDIRENT de;				/* file item entry */
	char path[MAX_PATH];			/* directory full path */
} GDDIR;

enum _FILE_TYPE {
	FILE_ISREG = 0,
	FILE_ISDIR = 1,
} FILE_TYPE;

typedef struct usagedata {
	char url[MAX_PATH];
	char data[1024];
} usagedata;

extern __declspec(thread) GDSSH *g_ssh;	/* current thread's active connection */
extern __declspec(thread) long g_gen;	/* g_ssh->generation at lock time */
extern SRWLOCK g_log_lock;

/* connection-pool aware locking (impl in pool.c):
 *   gd_lock()      pick a pooled connection (round-robin) into g_ssh, lock it
 *   gd_lock_conn() bind g_ssh to a specific connection (handle affinity), lock it
 *   gd_unlock()    release g_ssh's lock
 *   gd_pin()       make gd_lock() reuse c instead of round-robining (thread-local)
 *   gd_unpin()     drop the pin; gd_lock() round-robins again */
void gd_lock(void);
void gd_lock_conn(GDSSH* c);
void gd_unlock(void);
void gd_pin(GDSSH* c);
void gd_unpin(void);

/* file flags */
#define GD_READONLY   0x00
#define GD_READ       0x01
#define GD_WRITE      0x02
#define GD_APPEND     0x04
#define GD_CREAT      0x08
#define GD_TRUNC      0x10
#define GD_EXCL       0x20
#define GD_TEXT       0x40

/* file type flags */
#define GD_IFMT   0170000 /* type of file mask */
#define GD_IFSOCK 0140000 /* socket */
#define GD_IFLNK  0120000 /* symbolic link */
#define GD_IFREG  0100000 /* regular file */
#define GD_IFBLK  0060000 /* block special */
#define GD_IFDIR  0040000 /* directory */
#define GD_IFCHR  0020000 /* character special */
#define GD_IFIFO  0010000 /* named pipe */

/* macros to get file type */
#define GD_ISLNK(m) (((m) & GD_IFMT) == GD_IFLNK)
#define GD_ISREG(m) (((m) & GD_IFMT) == GD_IFREG)
#define GD_ISDIR(m) (((m) & GD_IFMT) == GD_IFDIR)
