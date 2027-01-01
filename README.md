# Mimir

<img src="artwork/mímisbrunnr.png" alt="mímisbrunnr" />

The server side of a file server: a virtual file system that shows every login its own private
directory and the server's shared directories it may see, and an HTTP server —
[Hermod](https://github.com/Vanaheimr/Hermod) — with a browser frontend for it.

The program that runs it, with its switches, banner and command line, is
[MimirCLI](https://github.com/Vanaheimr/MimirCLI), which carries this
repository as a submodule beside Hermod, Styx, MetrologicalCBOR.NET and
TOTP.NET.

> **Status: in use.** The virtual file system with a trash and old versions,
> logins with passwords and passkeys, mounts, the HTTP API, a file browser on
> it with the administration of the server, an SSH server for the
> administrators' command line, links and letter boxes for people without a
> login, WebDAV with locks, SFTP, sync over HTTPS and SSH, servers that
> replicate among themselves, and the library of the sync clients —
> `MimirSyncClient` — are there and tested. The client for Windows, macOS and
> Linux that uses it is [MimirSyncClientCLI](https://github.com/Vanaheimr/MimirSyncClientCLI).
> There are no releases or packages yet: it is built from source.

## What is where

| Folder | What |
|--------|------|
| `Mimir/FileSystem/` | `VirtualPath` — the only way a path gets in, refusing `..`, device names, trailing dots, control characters; `VirtualFileSystem` and the per-login `FileSystemView` that decides who sees and may change what |
| `Mimir/Storage/` | `IStorage` and its two implementations: `LocalStorage` (a directory on disk, jailed: no link below it is followed, writes are atomic, and a file can be replaced while it is read — on Windows on NTFS and ReFS) and `MemoryStorage` (for tests) |
| `Mimir/Accounts/` | the logins in `users.json`, passwords as PBKDF2 PHC strings via Hermod's `SecurePassword`; a new one has 12 characters at least (`Accounts.MinPasswordLength`), those it has already are kept; `Passkeys`, one JSON file per login |
| `Mimir/Versions/` | `Versions`: the trash and the old versions of files, kept beside what they are of. See below |
| `Mimir/Mounts/` | the mounts in `mounts.json`, with grants for a login, `@group` or `*`, read or read-write |
| `Mimir/Locks/` | `LockTable`: WebDAV's write locks, in memory — the virtual file system checks them for every protocol. See below |
| `Mimir/WebDAV/` | `IfHeader`, the If header of RFC 4918, parsed |
| `Mimir/Shares/` | the links for people without a login in `shares.json` — only the hashes of their tokens. See below |
| `Mimir/SSH/` | `MimirSshServer`: Hermod's SSH server, public keys only, with `SshKeys` — one OpenSSH authorized_keys file per login — and `MimirSftpFileSystem`, the virtual file system over SFTP. See below |
| `Mimir/Replication/` | `Replicator`: two or more servers that keep their files and logins alike — `ReplicationLog` (the journal of everything replicated, with a `VersionVector` per file), `Peers` (the other servers, in `peers.json`). See below |
| `Mimir/Server/` | `MimirServer`: Hermod's HTTP server, the API under `/api` (sessions in `MimirServer.Session.cs`, files in `MimirServer.Files.cs`, links in `MimirServer.Shares.cs`, letter boxes in `MimirServer.Drops.cs`, trash and versions in `MimirServer.Versions.cs`, passkeys in `MimirServer.Passkeys.cs`, the administration in `MimirServer.Administration.cs`), WebDAV under `/dav` (`MimirServer.WebDAV.cs`), and the frontend as a single-page application with a strict CSP; `SessionStore`, `LoginThrottle`, and `FileHTTP` for ranges and preconditions |
| `MimirSyncClient/` | the library of the sync clients — a project of its own, which needs nothing of the server: `SyncFolder` keeps a folder alike with one on the servers, `ServerPool` goes to the next server where one is down, `MimirApi` is the HTTP API it uses. See below |
| `Frontend/` | the web frontend: TypeScript, SCSS, webpack — no framework. Built by `Mimir.csproj` and embedded into the assembly. See below |
| `MimirTests/` | NUnit tests of all of the above — the sync client's with two servers that replicate, one of which goes down |

## The rules of the virtual file system

- `/` and every directory above a mount are made up by Mimir: read-only, and
  they show only what the login can see below them.
- `/home` is the login's private directory; nobody else's is reachable.
- A mount the login may not read does not exist for it — `NotFound`, not
  `AccessDenied`, so its name is not given away.
- Mount points and `/home` cannot be removed or moved; a move between two
  storages is refused (`CrossMount`) rather than turned into a copy. A copy
  goes anywhere.
- What is locked is changed only with the lock's token, by the login that
  took the lock — `Locked` (423) for everybody else, over every protocol.
- A mount whose directory is missing — a disk not mounted — is still listed,
  and answers `Unavailable`.
- Every request looks up the login and the mounts anew: a grant taken away
  counts at once.

## The HTTP API

Everything below `/api/v1`; a path after a route is a path of the virtual
file system as the login sees it, each segment percent-encoded on its own —
once: a file called `copy%20of.txt` is `copy%2520of.txt` there.

| Request | What it does |
|---------|--------------|
| `GET status` | who the server is — the only request without a login |
| `POST session` `{"login", "password"}` | signs a browser in: a session cookie, HttpOnly, SameSite=Strict, `__Host-` and Secure over TLS |
| `GET session` / `DELETE session` | who is signed in, with its `"quota"` and `"via"` (`session`, `passkey`, `basic`, `key`, `totp`) / signing out |
| `POST session/password` `{"current", "new"}` | another password for one's own login — every session of it ends, and this browser gets a new one; `403` `WrongPassword`, which counts as a wrong sign-in does |
| `POST session/passkey/options`, `POST session/passkey`, `passkeys` | [passkeys](#passkeys) |
| `versions/{path}`, `trash` | [trash and old versions](#trash-and-old-versions) |
| `admin/…` | [the administration](#the-administration) |
| `POST session/challenge`, `POST session/key` | signing in with an SSH key the login has — see [Signing in without a password](#signing-in-without-a-password) |
| `GET list/{path}` | the entry, and for a directory what is in it; `?hashes` with the SHA-256 of every file |
| `GET`, `HEAD files/{path}` | a file: one byte range with `Range`, `304` with `If-None-Match` or `If-Modified-Since`, `412` with `If-Match`; `?download` to save rather than show |
| `PUT files/{path}` | upload, streamed to the disk and put in place once complete; `If-None-Match: *` only where nothing is, `If-Match` only over that version, `If-Unmodified-Since` only over a file not changed since — `412` otherwise; `Repr-Digest` is checked; `Mimir-Modified: 2026-12-14T08:00:00.1234567Z` gives it that time of change |
| `DELETE files/{path}` | a file or an empty directory; `?recursive` for one that is not; `If-Match`, `If-Unmodified-Since` |
| `POST folders/{path}` | a new directory |
| `POST move` `{"from", "to", "overwrite"}` | rename or move, within one mount; `If-Match`, `If-Unmodified-Since` about `from` |
| `GET changes`, `GET changes/stream` | what changed — see [Sync](#sync) |
| `GET sync`, `GET sync/state/{path}`, `GET sync/servers` | the feed of the sync clients — see [The sync clients](#the-sync-clients) |
| `POST uploads`, `HEAD`, `GET`, `PATCH`, `DELETE uploads/{id}` | uploads in pieces — see [Sync](#sync) |

A listing is `{"path": "/photos", "entry": {...}, "entries": [{...}, ...]}`,
`entries` only for a directory and sorted by name. Every entry is
`{"name", "path", "type", "modified", "canWrite", "canRemove"}`, a file's also
with `"size"` and `"etag"`, and with `"sha256"` where Mimir knows it; `type` is `file`, `directory`, `home` (`/home`),
`mount` (a mount point) or `virtual` (a directory of Mimir's own, such as `/`).
Upload, new directory and move answer with the entry they made.

Errors are `{"error": "NotFound", "message": "..."}` with the status code that
fits: `400` for a path that is none, `403` for no access, `404`, `409` for what
exists already, is missing its parent or is not empty, `412` for a
precondition that does not hold, `507` (`QuotaExceeded`) for what does not fit
into a login's quota, `503` for a mount whose disk is not there. Every error below `/api` is one of these — also a path
refused before Mimir reads it, such as one with an encoded `/` in a segment
(`400`, `InvalidPath`). A move from one mount to another is `409` `CrossMount`:
copy, then remove. Removing or moving a mount point, `/home` or a directory of
Mimir's own, or moving something onto one, is `403` `AccessDenied`. The
message names every path as the login sees it.

Clients that are no browser send their login with every request, as HTTP
Basic — and only they are challenged for it, so that no browser shows its own
password dialog; a `401` to a browser challenges for `MimirSession`, the
sign-in of `POST session`, for which browsers have no dialog. Five wrong passwords from an address are free; after that it
waits, doubling up to a quarter of an hour. An IPv6 address counts with its
whole /64, as one machine has all of it; and only time forgets the count, not
a right password - else a login of one's own would clear it between two
guesses at another's. Given to `MimirSshServer` as well, the same brake counts
wrong one-time passwords over SSH, and an address that has to wait gets no SSH
connection until then. One address has at most 100 connections open at once
(`MaxConnectionsPerAddress`, an IPv6 one again with its /64), so that it cannot
hold all there are; over SSH, at most 3 that have not signed in yet.
Only an upload, by somebody signed in, may take hours (`UploadTimeout`); a request
header, the JSON of a sign-in and a body nobody reads get 30 seconds
(`ReceiveTimeout`), so that a client sending a byte a minute holds no connection
for longer. An address has at most 10 challenges for a sign-in with a key that
it has not used yet.
A request that changes something
is refused when a browser says it comes from another site (`Sec-Fetch-Site`,
`Origin`). Files are shown in the browser only where that runs nothing —
pictures, sound, video, plain text — and always in a sandbox; everything else
is a download.

Sessions live in memory: a restart signs everybody out. They end after 12
hours unused and after 30 days at the latest, and at once when their login is
removed or gets a new password.

### Signing in without a password

A client that is no browser can sign in two other ways, so that it keeps no
password:

- **With an SSH key the login has** — the same keys as for SFTP.
  `POST session/challenge` gives `{"challenge", "namespace", "expires"}`:
  32 random bytes, good for one sign-in within two minutes. The client signs
  them as OpenSSH's SSHSIG does (`ssh-keygen -Y sign -n mimir-sign-in@graphdefined.com`),
  the message being the login, a line feed and the challenge, and sends
  `POST session/key` `{"login", "challenge", "publicKey": "ssh-ed25519 AAAA...", "signature": "<SSH signature blob, base64>"}`.
  The answer is the session as `GET session` has it, with its `"token"` —
  sent from then on as `Authorization: Bearer <token>`, no cookie. A key
  counts as it does over SSH: an expired line, or one whose `from=` the
  address is not in, lets nobody in, nor does one bound to a `command=`. The
  session ends with the key: once the login does not have it any more, the
  token is refused. RSA keys sign with SHA-2, never SHA-1.
- **With time-based one-time passwords** of a secret the login has
  (`TotpSecrets`, one JSON file per login, readable by the server's user
  alone): Hermod's TOTP — 12 Base62 characters, HMAC-SHA256, made anew every
  30 seconds — as `Authorization: TOTP login="<base64>", totp="<base64>"` on
  every request. A token is good a slot before and after its own, for a
  minute and a half at most. Wrong ones count against the address as wrong
  passwords do. The same secret signs in over SSH (see below).

Both are replicated like the logins: the keys and the secrets go to every
server that keeps alike with this one, so a client that goes to another
server signs in there as well.

### Passkeys

WebAuthn, by Hermod: a passkey stands for the password and a second factor in
one, so the authenticator has to check who holds it — a PIN, a finger, a
face — every time.

| Request | What it does |
|---------|--------------|
| `POST session/passkey/options` | `{"ceremony", "options"}`: what `navigator.credentials.get()` is to be asked for |
| `POST session/passkey` `{"ceremony", "credential"}` | signs the browser in, as `POST session` does |
| `GET passkeys` | the login's own: `{"domain", "passkeys": [{"id", "name", "domain", "created", "lastUsed", "synced"}]}` |
| `POST passkeys/options` `{"password"}` | what `navigator.credentials.create()` is to be asked for — with the password once more, so that a browser left open is no way to a passkey |
| `POST passkeys` `{"ceremony", "name", "credential"}` | the new one kept; 20 per login at most |
| `DELETE passkeys/{id}` | one gone, and the sessions it began with it |

A challenge is good once, within two minutes. A passkey is for one domain:
the host name the browser was at, or `PasskeyDomain`; at a bare address there
are none. A new password leaves passkeys as they are.

### Trash and old versions

What is removed or replaced through Mimir, by whatever protocol, is kept for
`Versions.KeepFor` (none by default, 30 days in MimirCLI).

| Request | What it does |
|---------|--------------|
| `GET versions/{path}`, `?id=` | the old versions of a file, the newest first / the content of one, always a download |
| `POST versions/{path}` `{"restore": id}` | the file with the content of that one; what it is now becomes an old version |
| `GET trash/{path}` | what was removed below the path |
| `POST trash/{path}` `{"restore": id}` | it is back — beside what is there by now, where something is |
| `DELETE trash/{path}?id=`, `?all` | one thing, or everything below the path, gone for good |

- Of a file that changes often not every version stays: one a minute of the
  last hour, one an hour of the last day, one a day before that.
- Who may change a place may bring back and remove for good there; who may
  read it sees what is kept.
- It does not count toward a quota, but a login with one keeps as much again
  in old versions and trash at most. When the disk runs full, the oldest goes
  first — nothing of the last hour, though.
- Every server keeps its own; bringing something back is a change, which
  replicates. Changes on the disk behind Mimir's back are not kept.

### The administration

With `MimirServerOptions.Administration`, for the logins of its `Group`
alone — `403` for everybody else.

| Request | What it does |
|---------|--------------|
| `GET`, `POST admin/accounts` | the logins / `{"login", "password" or "generate": true, "groups", "quota"}`: a new one, a made-up password in the answer as `"generated"`, this once |
| `PATCH`, `DELETE admin/accounts/{login}`, `DELETE …/sessions` | any of these changed / the login gone, its files stay / signed out everywhere |
| `GET`, `POST admin/mounts` | the mounts / `{"path", "directory", "create", "grants": [{"principal", "access"}]}`: a new one |
| `PATCH`, `DELETE admin/mounts/{path}` | `{"grants"}`: who may do what from now on / the mount gone, what is in it stays |
| `GET`, `POST admin/peers`, `DELETE admin/peers/{name}`, `POST admin/peers/sync` | the other servers |
| `POST admin/confirm` `{"password"}` | the password once more |

- A change needs a session that began, or was confirmed with the password,
  within the last 15 minutes: `403` `ConfirmPassword` otherwise.
- `Administration.WhyNotMount` says which directories the browser may not
  mount. Without it, none: whoever got hold of an administrator's browser
  would otherwise read every file the server's process can.
- The last login of the group can neither be removed nor leave it, and nobody
  removes the login they are signed in with.
- Every change is in the log, with who made it and from where.

## Sync

What a sync client builds on — over the same API, with the same login.

**Hashes.** The ETag stays what it was, the time of the last change and the
length: a listing would otherwise have to read every file. Beside it Mimir
keeps the SHA-256 of every file it writes, hashed on the way to the disk,
and of every file it was asked to hash; it is trusted only while the file has
the length and the time it had then. It shows as `"sha256"` in entries and
changes, and as `Repr-Digest` (RFC 9530) on `GET`, `HEAD` and `PUT`;
`Want-Repr-Digest: sha-256=1` or `?hashes` on a listing have it computed where
it is not known. A `PUT` with `Repr-Digest: sha-256=:…:` is checked against
what arrived, and not written where the two differ (`400`, `DigestMismatch`).

**No lost changes.** `If-Match` and `If-Unmodified-Since` are asked twice:
before the upload is read, and once more after its last byte, right before
it replaces the file — with nobody else changing that file in between. Two
clients that both upload over the version they know: one wins, the other gets
`412` and its upload is thrown away. `DELETE` and `move` take them too.

**What changed.** `GET changes` without a cursor gives the cursor to start
from; `GET changes?since={cursor}` what changed after it, as the login sees
it, up to 1000 at a time (`"more": true` where there are more):

```json
{"cursor": "3f9a0c12-118", "more": false, "changes": [
  {"type": "created", "path": "/home/a.txt", "entry": {...}, "login": "alice", "time": "..."},
  {"type": "moved",   "path": "/photos/b.jpg", "from": "/photos/a.jpg", "entry": {...}, ...},
  {"type": "removed", "path": "/home/old.txt", ...},
  {"type": "rescan",  "path": "/", ...}]}
```

`type` is `created`, `changed` (also a new time of change), `removed`,
`moved` or `rescan`: a mount was added, removed or granted anew, or the
login's groups changed — list everything again. A move a login sees only one
side of is a `created` or a `removed` for it. `&wait=30` waits up to 30
seconds (60 at most) for a change. `GET changes/stream` sends the same as
Server-Sent Events — `event: changes` with the page as `data` and its cursor
as `id`, so that `Last-Event-ID` goes on from there — for as long as the
client listens, and ends when its login does.

The changes are kept in memory, the last 10,000. A cursor of before the
restart of the server, or too old, is `410` `CursorExpired`, the cursor to go
on from in `Mimir-Cursor` (and `event: reset` on the stream): list everything
again, then go on from there. Changes made on the disk behind Mimir's back
are not in the journal; a client compares from time to time. The sync
clients use [their own feed](#the-sync-clients), which knows them, outlives a
restart, and goes on on another server.

**Uploads in pieces.** For what is too big for one request:

| Request | What it does |
|---------|--------------|
| `POST uploads` `{"path", "length", "sha256", "modified"}` | begins one — `length`, `sha256` and `modified`, the time of change it is to have, may be `null`; `If-Match`, `If-None-Match`, `If-Unmodified-Since` are about the file it replaces — `201`, `Location: /api/v1/uploads/{id}` |
| `HEAD`, `GET uploads/{id}` | how far it got: `Upload-Offset`, `Upload-Length` |
| `PATCH uploads/{id}` | the next piece, `Upload-Offset` where it begins; `Upload-Complete: ?1` with the last one, after which it becomes the file and the answer is its entry |
| `DELETE uploads/{id}` | gives it up |

The header fields are those of the IETF's resumable uploads. A piece is
written as it arrives: a connection that breaks halfway leaves what came, and
`HEAD` says where to go on. A piece at another offset is `409`
`OffsetMismatch`, with the right `Upload-Offset`. The preconditions, the
quota and the SHA-256 are checked once more when it is complete. Uploads are
their login's alone, 32 at a time; one nothing arrived for in 24 hours is
given up, and so is every one when the server stops.

**The version of an upload.** With replication, the entry a `PUT`, the
last piece or a `move` answers with has the `version` the replication gave
the file at its path —
the one the feed shows for it — where that took no longer than two seconds.
The feed shows only the last state of a path: an upload and what came after
it — somebody removed it, changed it — may come as one. By that version a
client tells it from a server that never had the upload, which it sends the
file again.

**Quotas.** A login may have one, for its private directory: in
`users.json` as `"quota"` in bytes, shown in `GET session` as
`"quota": {"limit": 10737418240, "used": 1234}` (`"limit": null` without one).
What would not fit is refused before it is read where its length is known,
and otherwise when it arrives — `507`. A login above a quota made smaller
may still replace files with smaller ones and remove; mounts are not
counted.

## Replication

Two or more servers — on machines of their own — that keep alike, so that a
client can go to another one when its own is down. Each is a full server:
no master, every one takes changes, and they hand them on to each other.

**What replicates.** The private directory of every login; every mount that
the other server has at the same path — the directory it is in may differ,
and a mount only one server has stays its own; the logins with their
passwords, groups and quotas, their SSH keys, one-time password secrets and
passkeys, and the links and letter boxes for people without a login. A server
older than passkeys and letter boxes ignores them, and is not told again:
update all of them before the first is made. Not the mounts themselves (each server has its own disks),
nor the trash and the old versions, the WebDAV locks, the browsers signed in, the uploads in pieces going
on, or the change journal of the sync clients: those are each server's own.

**How.** Every server keeps the state of everything it replicates in
`replication/journal.jsonl` — a file of JSON lines, appended to, written
anew now and then with the last line of everything only — each with a
version vector: for every server that changed it, the number of its last
change. What changes through Mimir is compared with the disk and gets a new
version; what changes behind Mimir's back is found by a scan, at the start
and every 10 minutes. A server asks each peer, in a long poll, for what
changed since the number it had last, and applies it where its version
follows the one it has. The bytes come by their SHA-256 — from a file it has
already, where it has one with them (a move costs no transfer), or else from
the peer — and are checked against it; the time of the change comes along,
and so the ETag is the same on every server. Before a change is applied, the
file is compared with the disk once more: a change made here a moment ago is
not overwritten unseen. A disk that is not there — a mount whose directory is
missing — is not taken for everything on it removed.

**Conflicts.** A file changed on two servers before either saw the other's
change: every server makes the same choice. Something wins over nothing — a
change over a removal; a directory over a file; then the later time of change,
then the greater server id. The other is kept beside it, on every server, as
`report.sync-conflict-20261210-080000-a1b2c3d4.txt` — the time of the change
that lost, and the server it was made on. A directory removed on one server
while something came into it on another is kept, with that. A login or link
changed on both: the later change wins, without a copy. What was there before
a server replicated — what its first scan finds — gives way to every change,
and of two such states the one of the server that began first wins: a new
server that joins takes the logins of the others, the first login it made up
for itself included. Nothing of a peer is applied before that first scan, so
that what a server had is not taken for a change made since.

**The peers.** `peers.json` — beside `users.json`, and as secret as it — has
for every peer its name, URL, the secret both share, and, for a self-signed
certificate, its SHA-256 to pin it. A pinned peer is taken with a certificate
the system trusts as well, as a sync client does it: one that changed over to
a certificate from Let's Encrypt, renewed every few weeks, stays a peer. `GET /api/v1/replication/log?since=&max=&wait=`
and `GET /api/v1/replication/content/{sha256}` are for them only, with
`Authorization: Bearer <secret>` — never for a login — and are `404` on a
server without peers. A peer is trusted with everything: it may change every
file and every login. Plain `http://` sends the secret and every file in the
clear.

**What was removed** is remembered as removed, or a server or a sync client
that still has it would bring it back. After a year (`KeepRemovals`; null
for ever) a server forgets the files and directories among it, once a day,
as soon as every peer has asked for the changes after that one, and it has
got everything of the peer since. The year counts from when this server
learned of the removal. Logins, keys and links that were removed are never
forgotten: an old copy of the configuration would bring back a login somebody
was locked out with. What that means:

- A sync client that was away for longer than that keeps what was removed
  meanwhile, and does not send it up again unless it is changed there.
- A server put back from a backup older than that brings back what was
  removed since. Set it up anew instead: it gets everything of the others.
- A peer that is gone for good keeps the others from forgetting anything: the
  log says so, and removing the peer ends it.
- Servers of a version before this one forget nothing, and do no harm to
  those that do.

**Ids.** `replication/node.json` holds the server's id, made up at its first
start. A copy of the configuration directory on another machine would make two
servers one: remove `node.json` there, or the whole `replication/`, for a new
id. A journal that is lost makes a new id as well — its numbers are known to
the peers already.

## The sync clients

A folder on a computer kept alike with a folder on the servers — and kept
alike with whichever server is up. The library is `MimirSyncClient`, a
project of its own that needs nothing of the server; the programs for
Windows, macOS and Linux build on it.

**The feed.** `GET /api/v1/sync?since={cursor}&path=/home&wait=30` gives the
state of what a login sees, from the journal of the replication — which
outlives a restart and is had on every server alike, with changes made
behind Mimir's back found by its scan:

```json
{"node": "3f9a0c12d4e5b6a7", "cursor": "3f9a0c12d4e5b6a7.118.5c1e9a20", "reset": false, "more": false,
 "places": [{"path": "/home", "canWrite": true}, {"path": "/team", "canWrite": false}],
 "states": [
  {"path": "/home/a.txt", "type": "file", "deleted": false, "version": {"3f9a0c12d4e5b6a7": 118},
   "modified": "2026-12-14T08:00:00.1234567Z", "size": 5, "etag": "\"...\"", "sha256": "..."},
  {"path": "/home/old.txt", "type": "file", "deleted": true, "version": {"3f9a0c12d4e5b6a7": 117, "9b8a...": 4}}]}
```

A cursor is the server's own: its id, how far its journal was read, and
what the login saw then. Without one — or with one of another server, or of
this one when the login sees other mounts now — the feed begins anew with
the state of everything, and `"reset": true`. `GET sync/state/{path}` gives
the state of one file at once; `GET sync/servers` the servers that keep
alike with this one, with the SHA-256 of a certificate of their own — the
URLs of `peers.json`, which clients have to be able to reach, too.

**The client.** `SyncFolder` keeps the base of every file — what both sides
last agreed on — in `.mimir-sync/state.json` inside the folder, a name the
servers never take, and tells by it which side changed. A file goes up with
its SHA-256, which the server checks, and its time of change, which it
keeps; it comes down into a file of its own first, is checked, and takes the
place only where the one there is still as it was. A move here is a move
there. A file changed on both sides keeps the servers' version; the one here
becomes `report.sync-conflict-20261214-080000-a1b2c3d4.txt` — its time of
change and the client's id — and goes up as well. A change wins over a
removal. A folder that is not there — a disk not plugged in — is not taken
for everything removed. Names the computer cannot have, links, and what
operating systems and office programs leave beside the files
(`desktop.ini`, `.DS_Store`, `~$report.docx`, ...) are not synced.

**Another server.** `ServerPool` holds the servers, the preferred first,
and learns the others from `GET sync/servers`. A request goes to the first
that is up; one that cannot be reached is passed over for a while, a little
longer every time, and then asked first again. The client keeps a cursor for
every server: one it talked to before goes on from where it was; one it
never did gives the state of everything once, and files that are alike are
recognised by their SHA-256 — nothing is loaded again. A change a server
took and was gone with before it handed it on — the client knows, for the
servers' feed has not shown it back yet — is sent once more to the next one.

`ServerPool` signs in with the login's password (HTTP Basic), with an SSH
key — a `SyncKey`, which signs as the program has it sign: a key file, an
agent; the library itself has no SSH — signing in to each server when it
first talks to it and again where a server dropped the session, or with
one-time passwords, made by a function of the program for every request.

```csharp
using var servers = new ServerPool([ new SyncServer(new Uri("https://files.example.org/")) ], login, password);
// or: new ServerPool(servers, login, key)          - a SyncKey
// or: new ServerPool(servers, login, () => totp)   - the one-time password for now
await using var folder = new SyncFolder(new MimirApi(servers), @"C:\Users\alice\Mimir", "/home");
folder.Logged += (level, message) => Console.WriteLine($"{level}: {message}");
await folder.RunAsync(cancellationToken);   // or SyncAsync() for one pass
```

**Over SSH.** A server can be `ssh://files.example.org:8022` as well, with
the fingerprint of its host key — `new SyncServer(url, "SHA256:...")` — and
mixed with HTTPS servers in one pool, in one order to fail over. The library
has no SSH of its own here either: the program gives `ServerPool.OpenChannel`,
which opens the channel of the [sync subsystem](#sync-over-ssh) — signed in
with the login's key or its one-time passwords, never a password — and the
pool keeps one channel to each SSH server, opened when it is first asked. A
program without `OpenChannel` passes SSH servers over and says why.

## Links for people without a login

A login shares a file or a folder with a link — `/s/<token>` — that anybody
who has it opens without a login, to look through and download, never to
change. Optionally it ends at a time, and asks for a password.

| Request | What it does |
|---------|--------------|
| `GET shares` | the login's links: `{"shares": [{"id", "path", "created", "expires", "password"}]}` |
| `POST shares` `{"path", "expires", "password"}` | a new one — `201` with `"token"` and `"link"`, shown this once; `expires` an ISO 8601 time or `null`, `password` a string or `null` |
| `DELETE shares/{id}` | taking one back |
| `GET shared/{token}` | what it is: `{"locked", "expires", "entry"}` — while `locked`, no `entry` |
| `POST shared/{token}/unlock` `{"password"}` | `204` and a cookie that opens it in this browser — as long as a session lasts unused, or until the server starts again |
| `GET shared/{token}/list/{path}` | a folder below a shared one, as `list` has it |
| `GET`, `HEAD shared/{token}/files/{path}` | a file of it — the shared file itself at no path — with ranges and preconditions as `files` has them |

- **Only what the login may change** may be shared — a login that may only
  read a mount may not give it away — and nothing of Mimir's own, such as `/`.
- **A link reads through its login, at every use**, by the same rule: what
  the login can no longer change, see or find — a grant taken away, the file
  moved, the login removed — the link no longer gives away.
- **The token is 256 random bits**; `shares.json` keeps only its SHA-256, so
  the file gives no link away, and a link is shown once, when it is made.
  The `id` that names it is a part of that hash.
- **Below a link every path is the link's own**: entries carry `"path": "/sub/a.txt"`
  relative to what is shared and no `canWrite`, and messages name only those
  paths — nothing tells where the file is on the server, or whose it is.
- **A link that does not work is one answer**: never was, expired, taken
  back, its login or file gone — `404` `NoSuchShare` alike. A link that asks
  for its password answers `401` `PasswordRequired` with a challenge of the
  scheme `MimirShare`; wrong passwords count against the address as wrong
  sign-ins do.
- An expired link stops working at once, and leaves `shares.json` with the
  next change.

### Letter boxes

A folder shared with `"kind": "drop"` takes files from whoever has the link,
and shows nothing. `POST shares` takes `"label"` — what visitors read above
it — and `"maxBytes"` as well: 10 GiB where it is not said, `null` for no
limit. `GET shares` has them with `"kind"` and `"received"`, how much arrived
at this server.

| Request | What it does |
|---------|--------------|
| `GET shared/{token}` | `{"locked", "expires", "kind": "drop", "label"}` — never the folder's name |
| `POST shared/{token}/uploads` `{"name", "length", "sha256"}` | begins a file; the length has to be said |
| `GET`, `HEAD`, `PATCH`, `DELETE shared/{token}/uploads/{id}` | as [uploads in pieces](#sync) |

- **Nothing is told**: listing and downloading are `403`, a name that is taken
  becomes `plan (2).pdf` without a word, and errors name no path.
- **Nothing is replaced or removed**, and what arrived cannot be had back.
- **It cannot fill the disk**: a twentieth of it, or 10 GiB, stays free, 32
  files arrive at once at most, and `maxBytes` counts what is on its way.
- A link to read takes no uploads (`403`), and a link to one file shows that
  file alone.

## WebDAV

Below `/dav` the virtual file system is a network drive: RFC 4918, class 1
and 2, for Windows Explorer, the macOS Finder, Linux file managers, and every
program that speaks it.

- **Signing in is HTTP Basic**, for every client — with the same throttle as
  every other sign-in. `OPTIONS` answers without: clients ask it first.
- **`PROPFIND` to Depth 0 or 1.** Depth: infinity — the whole tree in one
  answer — is refused with `propfind-finite-depth`, as RFC 4918 allows.
- **Live properties only**: `resourcetype`, `displayname`,
  `getcontentlength`, `getcontenttype`, `getetag`, `getlastmodified`,
  `creationdate`, `supportedlock`, `lockdiscovery`. No dead properties are
  kept. `PROPPATCH` sets the time of change through Windows'
  `Win32LastModifiedTime`, takes Windows' other `Win32…` properties and
  forgets them — Windows takes a refusal for a failed upload — and refuses
  everything else; all of it, or none.
- **`PUT`** streams to the disk as the API's does, with `If-Match` and
  `If-None-Match` — asked once more right before the file is replaced — and
  `507` beyond a quota, with RFC 4331's `quota-not-exceeded`; `X-OC-Mtime`, as ownCloud's and Nextcloud's clients send
  it, sets the time of change. A `PUT` with `Content-Range` is refused.
- **`COPY` goes anywhere**, files keeping their time of change; **`MOVE`**
  within a mount or the private directory. A move into another answers `502`
  — RFC 4918's answer for another repository: the client copies and deletes,
  where it wants to. `Overwrite: T` replaces a directory as well, with all in
  it, and only after everything else was checked.
- **`DELETE`** removes a directory with all in it, as WebDAV has it.
- `GET` on a directory is a plain page of what is in it, for a browser.

### Locks

`LOCK` and `UNLOCK`, exclusive and shared write locks, Depth 0 or infinity,
as `LockTable` keeps them — in memory: a restart ends them, as it ends the
sessions.

- A lock lasts what the client asks for, an hour at most, ten minutes where
  it does not say; a `LOCK` without a body and with the token in `If`
  refreshes it. A `LOCK` where nothing is makes an empty file.
- **A token counts only for the login that took the lock.** Another login
  that gives it along finds the file locked all the same; `lockdiscovery`
  shows the lock to everybody, and its token only to its holder.
- **The virtual file system checks the locks, not WebDAV.** The JSON API,
  which cannot give a token along, finds what is locked `Locked` (423) — a
  file somebody has open in Word is not replaced through the file browser —
  nor over SFTP.
- Depth 0 on a directory keeps what is in it: nothing added to it, nothing
  taken from it without the token. A file in it may change.
- A lock does not go along with what it is on: moved away or removed, it
  ends.
- The If header (RFC 4918, Section 10.4) is checked as a precondition —
  tagged and untagged lists, lock tokens, entity tags, `Not` — and gives the
  tokens along.

## SSH

`MimirSshServer.Start(new MimirSshServerOptions { FileSystem, Keys, HostKey, ... })`
starts Hermod's SSH server for the logins of the file system:

- **Public keys**, each login's in a file of its own in `SshKeys`'
  directory, as OpenSSH's authorized_keys has them — options such as
  `from=`, `restrict` or `expiry-time` included. A key file lets nobody in on
  its own: the login has to exist as well.
- **One-time passwords**, where `Totp` is given and the login has a secret
  there: asked for with `keyboard-interactive` (OpenSSH's `ssh` types them,
  or takes them from `hermod-ssh-totp` as its `SSH_ASKPASS`), or sent bound
  to the connection with Hermod's method `totp@open.charging.cloud`, which
  makes a token useless in any other connection. Taking the secret away ends
  what signed in with it, as for a key. Passwords are taken over SSH never.
- **SFTP** for every login with a key — see below. `Sftp = false` leaves it
  out; then only the logins of `ShellGroup` may sign in at all.
- **A shell channel** goes to the `ShellHandler` — in MimirCLI, its command
  line — for the logins of `ShellGroup` (`admins`) alone. Nobody gets a shell
  of the machine, an `exec` of a command of their choosing, or a tunnel.
- **What let a login in is asked again** whenever it or its keys change
  through `Accounts` or `SshKeys` — both raise `Changed`: a removed login or
  a key taken away end the sessions it has open at once, a login taken out
  of the group its shells; and every new session asks again before it
  begins. A new password leaves a session signed in with a key alone.
- **The sync subsystem** `mimir-sync@graphdefined.com` for every login with
  a key or a one-time password secret — see below; `Sync = false` leaves it
  out, and without `Replication` it has no feed and no servers to name.
- `Port` is the one bound (give 0 for the system's choice), `HostKey` the
  fingerprint as ssh shows it, `KnownHostsLine(host)` the line a client's
  known_hosts needs, `Sessions` who is signed in — `Kind` says `shell`,
  `sftp` or `sync` — `End(login, because)` ends theirs.

### SFTP

The `sftp` subsystem is the login's view of the virtual file system, as
`MimirSftpFileSystem` serves it over Hermod's SFTP server (version 3, with
OpenSSH's extensions): `sftp`, WinSCP, FileZilla, rclone, sshfs.

- **What a login sees and may do is what it may over HTTP and WebDAV**: the
  same `FileSystemView`, asked anew for every request. A client begins in
  `/home`; `..` stops at `/`. A file shows `0644` where the login may write
  it and `0444` where not, a directory `0755` or `0555`.
- **A file opened for writing is written next to where it belongs**, under
  a name of Mimir's own — in any order, as sshfs writes, or appended to — and
  becomes the file when the client closes it, all of it at once. Until then
  everybody else reads what it was; a session that ends with a file still
  open — the connection gone, the session ended — throws it away, and the
  file stays as it was. A file opened to be read and written begins with
  what is in it.
- **The session that writes a file sees it at once**, as far as it is
  written: `stat`, listings and another open show it, and all handles opened
  since share it. Each close makes the file what is written by then. It can be
  renamed and removed before it is closed, and a close that comes late brings
  nothing back; a rename makes it the file under its new name. sshfs needs
  this: it sends the close after the program has gone on, and the next
  program may be faster.
- **Locks hold**: SFTP has no lock tokens to give along, so what is locked
  over WebDAV is `Permission denied` here — at the open, and again at the
  close, should somebody have locked the file meanwhile.
- `rename` refuses where something is at the new path, as SFTP has it;
  `posix-rename@openssh.com` replaces a file in one step. A move into another
  mount is refused, as everywhere — the client copies.
- `remove` is for files, `rmdir` for empty directories.
- **A name that is no valid UTF-8 is refused**, as over HTTP, and nothing is
  stored: an old disk with names in Latin-1 is an error per file, not two
  files that become one.
- **A quota holds**: a file that grows is checked a mebibyte ahead, and once
  more when it is closed — beyond the quota it is `Failure`, and the file
  stays as it was.
- **SETSTAT** sets the size and the time of the last change — on an open
  file, at the moment it is written, which is what `put -p` needs. Mimir
  keeps no owners and no permissions but who may write. A change of the owner
  is refused, and then nothing of the request is done. A mode other than the
  one shown is passed over without a word where the login may write, because
  `put -p`, `scp -r` and Midnight Commander send that of the local file along:
  a `chmod` seems to work, but changes nothing. Where the login may not write,
  it is `Permission denied`.
- No symbolic links: Mimir's storages have none.

### Sync over SSH

What a sync client does over HTTP, it can do over a channel of an SSH
connection: the subsystem `mimir-sync@graphdefined.com`, with Hermod's
message frames — HELLO with the subprotocol `mimir-sync.1`, then binary
messages — and in every message one CBOR map (RFC 8949) with text keys. One
channel carries many requests at once: a feed that waits holds up nothing.

| Request `{"id": 7, "op": ...}` | What else it has | The result |
|---|---|---|
| `feed` | `since`, `path`, `wait` (seconds, at most 60), `max` | `node`, `cursor`, `reset`, `more`, `places`, `states` — as `GET sync` |
| `state` | `path` | the state of one file, as `GET sync/state/{path}` |
| `servers` | — | `servers`: `url`, `name`, `certificate` |
| `get` | `path` | the file in `data` pieces first, then `length`, `etag`, `sha256` |
| `put` | `path`, `length`, `sha256`, `modified`, `ifMatch` or `onlyIfNew` | the file in `data` pieces after it; then `entry`: `path`, `type`, `modified`, `size`, `etag`, `sha256` — and `version`, as over HTTP |
| `mkdir` | `path` | `entry` — 409 `AlreadyExists` where one is |
| `delete` | `path`, `ifMatch`, `recursive` | `{}` |
| `move` | `from`, `to`, `ifMatch`, `overwrite` | `entry`, at its new path — with `version`, as over HTTP |
| `cancel` | `of`: the id of a request | — the request ends, and nothing more is said of it |

- **An answer** is `{"id": 7, "result": {...}}` or `{"id": 7, "error":
  {"status": 412, "code": "AlreadyExists", "message": "..."}}` — the status
  numbers and codes of the HTTP API.
- **A file** goes in `{"id": 7, "data": <bytes>}` pieces of at most 256 KiB.
  A `put` is written next to where it belongs and becomes the file only once
  all of it is there, its length and SHA-256 checked and `ifMatch` asked
  once more — or is thrown away, and the file stays as it was. A client that
  sends faster than the storage writes is held back by SSH's window.
- **SHA-256 values** are byte strings, times are tag 0 with seven decimals,
  as the HTTP API has them.
- **Who may** is the login the SSH connection signed in with, asked anew for
  every request, as over HTTP. Taking its key or secret away closes the
  channel at once, with why.
- At most 64 requests at once on a channel; beyond that, 503.

## The file browser

The frontend is a file browser on the API above, at `/files/<path>`: one URL
per folder, so that the back button, bookmarks and new tabs work, and the
server answers every URL below `/files` with the application, whatever its
last name ends in.

- Signing in sends back to the page that asked for it — never to another
  site, whatever `?next=` says.
- Folders first, names in natural order ("file 2" before "file 10"); sort by
  name, size or time, kept in the browser.
- Uploads by button or by dropping, files and whole folders — empty ones,
  too —, one after the other, with progress, in a panel that stays while you
  go to other folders. A file of the same name is replaced only when you say
  so, for one or for all of them.
- **A connection that breaks costs a pause, not the upload**: files above
  8 MiB go in pieces and go on where they were. One that was not finished
  when the page was closed is named in the panel, and goes on once the same
  file is picked for the same folder again, within a day.
- **Trash** and the old versions of a file, brought back with one click.
- **Your login**, behind its name: another password, and passkeys.
- **Administration**, for those who may: logins, shared folders, other
  servers.
- Pictures, video, sound and short texts open in a preview, with the arrow
  keys for the next and the previous; everything else is a download.
- New folder, rename, delete — with the server's rules for names checked
  before the request, and buttons only where the login may change things.
- A session that ends — signed out elsewhere, a new password, `sessions end`
  at the prompt — leads to signing in, and back.
- Share a file or folder with the share button: for 7 days, 1, 30 or until
  taken back, with a password or without; the link is shown once, to copy.
  A folder can be a letter box instead.
  **Shared links** at the top lists the login's links, and takes them back.
- `/s/<token>` is the page of a link, without a login: the file to download,
  with a preview of pictures, video and sound, or the folder to look through
  — or a place to drop files onto, for a letter box, or the question for its
  password.
- **Live**: what changes — in another tab, over WebDAV or SFTP, from a sync
  client — shows up in the folder shown without a click on Refresh. The page
  listens to `GET changes/stream` while somebody is signed in, and reads a
  folder again a moment after the last change that touches it. It is one
  HTTP/1.1 connection per tab; a browser allows six per server, so a seventh
  tab of the same server waits.
- **Quota**: where the login has one, a bar at the top shows how much of it
  is used — yellow from 90 %, red when full — and moves with every change in
  `/home`. An upload that does not fit is refused before it is sent.

`src/browser/logic.ts`, `src/changes/logic.ts`, `src/shares/logic.ts`,
`src/uploads/logic.ts`, `src/admin/logic.ts`, `src/passkeys/encoding.ts` and
`src/navigation.ts` are pure and checked by `npm test`; so are
`src/api/paths.ts` and `src/format.ts`.

## Build and test

Mimir builds within the MimirCLI checkout, where Hermod, Styx,
MetrologicalCBOR.NET and TOTP.NET sit beside it in `libs/`:

```powershell
dotnet test "D:\path\to\MimirCLI\libs\Mimir\MimirTests\MimirTests.csproj"
```

```powershell
npm --prefix "D:\path\to\MimirCLI\libs\Mimir\Frontend" test
```

The first build runs `npm install` and webpack, so Node.js 22.18 or newer has to
be on the PATH. `-p:SkipFrontendBuild=true` skips both and embeds whatever
`Frontend/dist` holds; `npm run watch` in `Frontend/` together with MimirCLI's
`--frontend <dist>` serves the frontend from disk while it is worked on.

## Tested with

Besides the tests above, Mimir was run on Debian 13 (WSL) against these
clients, on 2026-12-14:

| Client | What was done | Result |
|--------|---------------|--------|
| litmus 0.13, WebDAV | `basic`, `copymove`, `props`, `locks`, `http` | all pass but six: `propset`, `propmanyns`, `propget` and three times `owner_modify` set dead properties, which Mimir does not keep (see [WebDAV](#webdav)) |
| rclone 1.60, WebDAV (`vendor = owncloud`) | copy up and down, check, incremental sync, move, purge; Unicode names, spaces, 20 MiB | identical, times of change kept |
| rclone 1.60, SFTP | the same | identical, times of change kept |
| sshfs (FUSE 3.17) | `cp`, `>>`, `sed -i`, `dd conv=notrunc`, `truncate`, `touch -d`, `mv` over a file, Unicode, `rm -r`, `df` | all as on a local disk; symbolic links and `rmdir` of a full directory refused |
| curl | an upload in pieces cut off after 6 MiB of 20, then gone on with | complete, SHA-256 and content identical |

Not run yet: Windows Explorer and macOS Finder (they need TLS with a
certificate they trust, or Windows a registry change for Basic over plain
HTTP), davfs2 (mounting needs root).

## License

GNU Affero General Public License v3.0 — see [LICENSE](LICENSE).
