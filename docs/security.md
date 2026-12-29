# Security

What the service can and cannot do, how requests are checked, and its limits.

- **Read-only:** there are no write or mutating tools, and the service needs no privileges.
- **Check order** for HTTP requests: path other than `/mcp` is `404`, then any `Origin` header or a `Host`
  header that is not allowed is `403` (DNS-rebinding protection, see below), then a missing or wrong token is `401`, then the
  method (`POST` and `GET` only, else `405`). Protocol errors in the request itself (400, 408, 411, 413, 431) are
  answered before that. `POST` with a `Content-Type` other than `application/json` is `415`, and `GET` without
  `Accept: text/event-stream` is `406`.
- **DNS rebinding:** a web page can point its own name at `127.0.0.1` and so reach a local server from the browser. CLI
  clients do not send `Origin`, so any request with one is refused. Browsers may omit it, but then `Host` still names the
  foreign site. On TCP the server accepts only `localhost`, `127.0.0.1`, `[::1]`, the address it is bound to (unless that is
  the wildcard `0.0.0.0` or `[::]`) and the entries of `SYSMON_ALLOWED_HOSTS`, with any port; a missing `Host` is refused
  too. On a Unix socket `Host` is checked only when `SYSMON_ALLOWED_HOSTS` is set.
- **Token:** the SHA-256 of the presented `Authorization` header value is compared with the SHA-256 of
  `Bearer <token>` using `CryptographicOperations.FixedTimeEquals`, so neither timing nor length leaks. The token is
  never written to a log. It is optional: with no token, any local process that can connect is served.
- **Limits:**

  | Limit | Value |
  |---|---|
  | Request body | 64 KiB (413 above; chunked bodies get 411). Normal requests have a few KB; handling one takes a multiple of its size |
  | Request text in an error | the first 200 characters |
  | Request headers | 16 KiB (431 above) |
  | Header deadline | 10 s for the whole header block (408), so trickling bytes does not hold a connection |
  | Body deadline / write timeout | 10 s / 5 s |
  | Concurrent connections | 256, of which at most 32 are open streams; then the oldest connection that has sent no complete request, or was refused, is dropped. If all are being served, the new one waits up to 250 ms for a place and then gets 503 with `Retry-After: 1`. Up to 512 more connections (at most `net.core.somaxconn`) wait in the kernel |
  | Unread request data in the kernel | a 32 KiB receive buffer per TCP connection (the kernel doubles it), because it counts against the memory limit of the service |
  | Request body bytes held at once | 8 MiB across all connections (bodies up to 16 KiB do not count), in buffers rented from a private pool; a request that does not fit gets 503 with `Retry-After: 1` |
  | Request id | 256 bytes as sent, with quotes and escapes (`-32600` above), because a subscription keeps it |
  | Client name and version | cut to the 200 characters that the log shows, because an open stream keeps them |
  | Push subscribers | 32, each with a queue of 16 messages (overflow drops the subscriber) |
  | Stdio line | 1 MiB; a longer line is skipped with an error response |
  | SSE keepalive | every 15 s |
  | Graceful shutdown | streams get up to 2 s to finish |

- **Unix socket:** at start, an existing path is removed only if it is a socket **and** nobody answers on it. A regular
  file, or a socket in use, makes the server refuse to start (exit 1). The mode is set before `listen()`, and the socket
  is removed on shutdown. Put it in a 0750 directory (`RuntimeDirectory`).
- **Loopback by default:** the default address is `tcp://127.0.0.1:8765`. Non-loopback binds must be chosen explicitly.
- **No sessions:** the server never creates an `Mcp-Session-Id`. Legacy state exists only for a stdio process.
- The server reads only the variables in the [configuration reference](configuration.md#environment-variables) and never enumerates the environment.
- **Event history:** `events.jsonl` (always created 0600, whatever the umask, and tightened to 0600 if found wider; in the 0700 state directory) holds status changes, kill identities and host snapshots (names, uids, ids and numbers), never command lines or environments. It is the only file the service writes.
- **No command lines or environments:** the server never reads `/proc/<pid>/cmdline` or `/proc/<pid>/environ`. A process is identified by `comm`, `status` (`Name`, `PPid`, `Uid`, `VmRSS`) and `cgroup` only (see [Identifying killed processes](tools.md#identifying-killed-processes)). The command line that earlyoom (1.8 and later) writes into its kill log is cut from `recent_log`. It may span several log entries, so short entries that earlyoom logs within a second after a kill are left out too.
- **Client hooks:** `--hook` is read-only like the service. It runs as the agent user, so it has that user's rights and
  nothing more; it only talks to the service and writes a small state file per client session under `$XDG_RUNTIME_DIR/sysmon-hook/` (0700),
  or `/tmp/sysmon-hook-<uid>/` if the runtime directory cannot be written. A directory of another user, a symlink or one that others can write is not used.
  It can only add context text or deny a tool call (a heavy shell command at `critical`); it cannot run or change
  anything. The installed hooks take their settings from a root-owned file (`--config`), not from the environment, which a
  project can set. Inside a sandbox whose user namespace has no root (bubblewrap), root's file shows as the overflow uid,
  which then counts as root ([hooks guide](hooks.md#settings)). They guard against mistakes, not against a hostile agent: whoever controls the environment of the client can
  still stop a program from working. It always exits 0 and fails open. The token reaches it through `SYSMON_TOKEN_FILE`, never
  through the world-readable config.
- **Who answers the hooks:** over loopback TCP a hook talks only to a listener of root, a system or systemd dynamic user, or its own
  user, because any user can listen on port 8765 while the service is down. On shared machines prefer the
  [Unix socket variant](deployment.md#deployment-systemd).
- **Home directories:** the service needs only the free space of `/home`, never a file in it. The unit makes `/home` read-only but does not
  hide it, so the file permissions decide what the service could read: private files stay closed to its unprivileged user
  ([hardening](deployment.md#deployment-systemd)).
- **Child programs:** `journalctl` and `systemctl` are started from fixed system directories with `/` as the working directory,
  never from `PATH` or the project directory, and without the token in their environment.
- **The `docker` group is root-equivalent.** "The agent cannot stop or change the service" holds only if the agent user
  is not in the `docker` group. On VMs where agents run containers it is, so the service then guards against mistakes,
  not against a hostile agent (the same holds for the hooks: such an agent can also stop them from asking).
