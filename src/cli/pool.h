// src/cli/pool.h
#pragma once
#include "config.h"

#define GD_POOL_MIN 1
#define GD_POOL_MAX 16

typedef struct {
	GDSSH* conn[GD_POOL_MAX];
	volatile long size;		/* grows while the pool opens in the background */
	volatile long rr;		/* round-robin counter */
} GDPOOL;

extern GDPOOL g_pool;

/* Build the first SSH connection, then open the rest up to `size` (clamped to
 * [GD_POOL_MIN, GD_POOL_MAX]) on a background thread, stopping at the first
 * that fails. Returns 1 once the first is up, 0 if it could not be built. */
int gd_pool_init(int size);

/* Gracefully tear down every pooled connection. Returns 0 without touching them
 * if the background thread is still opening one. */
int gd_pool_free(void);

/* Round-robin a connection for new/stateless work. */
GDSSH* gd_pool_pick(void);

/* Index of c within the pool, or -1 if it is not pooled. For logging: a
 * reconnect line is far easier to read when it names which connection moved. */
int gd_pool_index(const GDSSH* c);
