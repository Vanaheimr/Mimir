# Mimir

<img src="artwork/mímisbrunnr.png" alt="mímisbrunnr" />

The server side of a file server: a virtual file system that shows every login its own private
directory and the server's shared directories it may see, and an HTTP server —
[Hermod](https://github.com/Vanaheimr/Hermod) — with a browser frontend for it.

The program that runs it, with its switches, banner and command line, is
[MimirCLI](https://github.com/Vanaheimr/MimirCLI), which carries this
repository as a submodule beside Hermod and Styx.

> **Status: early.** The virtual file system, logins, mounts, the HTTP API
> — signing in, listing, downloading with ranges, streamed uploads, folders,
> removing and moving — a file browser on it, an SSH server for the
> administrators' command line, and links for people without a login are
> there and tested. WebDAV, SFTP and sync are the next phases. Clients for Windows, macOS and Linux are
> planned as sister projects.

## What is where

| Folder | What |
|--------|------|
| `Mimir/FileSystem/` | `VirtualPath` — the only way a path gets in, refusing `..`, device names, trailing dots, control characters; `VirtualFileSystem` and the per-login `FileSystemView` that decides who sees and may change what |
| `Mimir/Storage/` | `IStorage` and its two implementations: `LocalStorage` (a directory on disk, jailed: no link below it is followed, writes are atomic) and `MemoryStorage` (for tests) |
| `Mimir/Accounts/` | the logins in `users.json`, passwords as PBKDF2 PHC strings via Hermod's `SecurePassword` |
| `Mimir/Mounts/` | the mounts in `mounts.json`, with grants for a login, `@group` or `*`, read or read-write |
| `Mimir/Shares/` | the links for people without a login in `shares.json` — only the hashes of their tokens. See below |
| `Mimir/SSH/` | `MimirSshServer`: Hermod's SSH server, public keys only, with `SshKeys` — one OpenSSH authorized_keys file per login. See below |
| `Mimir/Server/` | `MimirServer`: Hermod's HTTP server, the API under `/api` (sessions in `MimirServer.Session.cs`, files in `MimirServer.Files.cs`, links in `MimirServer.Shares.cs`), and the frontend as a single-page application with a strict CSP; `SessionStore`, `LoginThrottle`, and `FileHTTP` for ranges and preconditions |
| `Frontend/` | the web frontend: TypeScript, SCSS, webpack — no framework. Built by `Mimir.csproj` and embedded into the assembly. See below |
| `MimirTests/` | NUnit tests of all of the above |

## The rules of the virtual file system

- `/` and every directory above a mount are made up by Mimir: read-only, and
  they show only what the login can see below them.
- `/home` is the login's private directory; nobody else's is reachable.
- A mount the login may not read does not exist for it — `NotFound`, not
  `AccessDenied`, so its name is not given away.
- Mount points and `/home` cannot be removed or moved; a move between two
  storages is refused (`CrossMount`) rather than turned into a copy.
- A mount whose directory is missing — a disk not mounted — is still listed,
  and answers `Unavailable`.
- Every request looks up the login and the mounts anew: a grant taken away
  counts at once.

## The HTTP API

Everything below `/api/v1`; a path after a route is a path of the virtual
file system as the login sees it, each segment percent-encoded on its own.

| Request | What it does |
|---------|--------------|
| `GET status` | who the server is — the only request without a login |
| `POST session` `{"login", "password"}` | signs a browser in: a session cookie, HttpOnly, SameSite=Strict, `__Host-` and Secure over TLS |
| `GET session` / `DELETE session` | who is signed in / signing out |
| `GET list/{path}` | the entry, and for a directory what is in it |
| `GET`, `HEAD files/{path}` | a file: one byte range with `Range`, `304` with `If-None-Match` or `If-Modified-Since`, `412` with `If-Match`; `?download` to save rather than show |
| `PUT files/{path}` | upload, streamed to the disk and put in place once complete; `If-None-Match: *` only where nothing is, `If-Match` only over that version, `If-Unmodified-Since` only over a file not changed since — `412` otherwise |
| `DELETE files/{path}` | a file or an empty directory; `?recursive` for one that is not |
| `POST folders/{path}` | a new directory |
| `POST move` `{"from", "to", "overwrite"}` | rename or move, within one mount |

A listing is `{"path": "/photos", "entry": {...}, "entries": [{...}, ...]}`,
`entries` only for a directory and sorted by name. Every entry is
`{"name", "path", "type", "modified", "canWrite", "canRemove"}`, a file's also
with `"size"` and `"etag"`; `type` is `file`, `directory`, `home` (`/home`),
`mount` (a mount point) or `virtual` (a directory of Mimir's own, such as `/`).
Upload, new directory and move answer with the entry they made.

Errors are `{"error": "NotFound", "message": "..."}` with the status code that
fits: `400` for a path that is none, `403` for no access, `404`, `409` for what
exists already, is missing its parent or is not empty, `503` for a mount whose
disk is not there. Every error below `/api` is one of these — also a path
refused before Mimir reads it, such as one with an encoded `/` in a segment
(`400`, `InvalidPath`). A move from one mount to another is `409` `CrossMount`:
copy, then remove. Removing or moving a mount point, `/home` or a directory of
Mimir's own, or moving something onto one, is `403` `AccessDenied`. The
message names every path as the login sees it.

Clients that are no browser send their login with every request, as HTTP
Basic — and only they are challenged for it, so that no browser shows its own
password dialog; a `401` to a browser challenges for `MimirSession`, the
sign-in of `POST session`, for which browsers have no dialog. Five wrong passwords from an address are free; after that it
waits, doubling up to a quarter of an hour. A request that changes something
is refused when a browser says it comes from another site (`Sec-Fetch-Site`,
`Origin`). Files are shown in the browser only where that runs nothing —
pictures, sound, video, plain text — and always in a sandbox; everything else
is a download.

Sessions live in memory: a restart signs everybody out. They end after 12
hours unused and after 30 days at the latest, and at once when their login is
removed or gets a new password.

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

## SSH

`MimirSshServer.Start(new MimirSshServerOptions { FileSystem, Keys, HostKey, ... })`
starts Hermod's SSH server for the logins of the file system:

- **Public keys only**, each login's in a file of its own in `SshKeys`'
  directory, as OpenSSH's authorized_keys has them — options such as
  `from=`, `restrict` or `expiry-time` included. A key file lets nobody in on
  its own: the login has to exist as well.
- **A shell channel** goes to the `ShellHandler` — in MimirCLI, its command
  line — for the logins of `ShellGroup` (`admins`) alone. Nobody gets a shell
  of the machine, an `exec` of a command of their choosing, or a tunnel; a
  login outside the group is turned away right after it signed in. SFTP for
  every login comes on the same port in a later phase.
- **What let a login in is asked again** whenever it or its keys change
  through `Accounts` or `SshKeys` — both raise `Changed`: a removed login, one
  taken out of the group, a key taken away end the sessions it has open at
  once, and every new shell asks again before it begins. A new password
  leaves a session signed in with a key alone.
- `Port` is the one bound (give 0 for the system's choice), `HostKey` the
  fingerprint as ssh shows it, `KnownHostsLine(host)` the line a client's
  known_hosts needs, `Sessions` who is signed in, `End(login, because)` ends
  theirs.

## The file browser

The frontend is a file browser on the API above, at `/files/<path>`: one URL
per folder, so that the back button, bookmarks and new tabs work, and the
server answers every URL below `/files` with the application, whatever its
last name ends in.

- Signing in sends back to the page that asked for it — never to another
  site, whatever `?next=` says.
- Folders first, names in natural order ("file 2" before "file 10"); sort by
  name, size or time, kept in the browser.
- Uploads by button or by dropping files, one after the other, with
  progress, in a panel that stays while you go to other folders. A file of
  the same name is replaced only when you say so. Dropped folders are left
  out for now.
- Pictures, video, sound and short texts open in a preview, with the arrow
  keys for the next and the previous; everything else is a download.
- New folder, rename, delete — with the server's rules for names checked
  before the request, and buttons only where the login may change things.
- A session that ends — signed out elsewhere, a new password, `sessions end`
  at the prompt — leads to signing in, and back.
- Share a file or folder with the share button: for 7 days, 1, 30 or until
  taken back, with a password or without; the link is shown once, to copy.
  **Shared links** at the top lists the login's links, and takes them back.
- `/s/<token>` is the page of a link, without a login: the file to download,
  with a preview of pictures, video and sound, or the folder to look through
  — or the question for its password.

`src/browser/logic.ts`, `src/shares/logic.ts` and `src/navigation.ts` are
pure and checked by `npm test`; so are `src/api/paths.ts` and `src/format.ts`.

## Build and test

Mimir builds within the MimirCLI checkout, where Hermod and Styx sit beside it
in `libs/`:

```powershell
dotnet test "D:\path\to\MimirCLI\libs\Mimir\MimirTests\MimirTests.csproj"
```

```powershell
npm --prefix "D:\path\to\MimirCLI\libs\Mimir\Frontend" test
```

The first build runs `npm install` and webpack, so Node.js 22 or newer has to
be on the PATH. `-p:SkipFrontendBuild=true` skips both and embeds whatever
`Frontend/dist` holds; `npm run watch` in `Frontend/` together with MimirCLI's
`--frontend <dist>` serves the frontend from disk while it is worked on.

## License

GNU Affero General Public License v3.0 — see [LICENSE](LICENSE).
