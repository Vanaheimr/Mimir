# Mimir

The server side of a file server in the spirit of Dropbox and ownCloud, as a
.NET library: a virtual file system that shows every login its own private
directory and the server's shared directories it may see, and an HTTP server —
[Hermod](https://github.com/Vanaheimr/Hermod) — with a browser frontend for it.

The program that runs it, with its switches, banner and command line, is
[MimirCLI](https://github.com/Vanaheimr/MimirCLI), which carries this
repository as a submodule beside Hermod and Styx.

> **Status: early.** The virtual file system, logins, mounts and the HTTP API
> — signing in, listing, downloading with ranges, streamed uploads, folders,
> removing and moving — are there and tested. The file browser in the
> frontend, share links, WebDAV, SFTP/FISH and sync are the next phases.
> Clients for Windows, macOS and Linux are planned as sister projects.

## What is where

| Folder | What |
|--------|------|
| `Mimir/FileSystem/` | `VirtualPath` — the only way a path gets in, refusing `..`, device names, trailing dots, control characters; `VirtualFileSystem` and the per-login `FileSystemView` that decides who sees and may change what |
| `Mimir/Storage/` | `IStorage` and its two implementations: `LocalStorage` (a directory on disk, jailed: no link below it is followed, writes are atomic) and `MemoryStorage` (for tests) |
| `Mimir/Accounts/` | the logins in `users.json`, passwords as PBKDF2 PHC strings via Hermod's `SecurePassword` |
| `Mimir/Mounts/` | the mounts in `mounts.json`, with grants for a login, `@group` or `*`, read or read-write |
| `Mimir/Server/` | `MimirServer`: Hermod's HTTP server, the API under `/api` (sessions in `MimirServer.Session.cs`, files in `MimirServer.Files.cs`), and the frontend as a single-page application with a strict CSP; `SessionStore`, `LoginThrottle`, and `FileHTTP` for ranges and preconditions |
| `Frontend/` | the web frontend: TypeScript, SCSS, webpack — no framework. Built by `Mimir.csproj` and embedded into the assembly |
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
| `PUT files/{path}` | upload, streamed to the disk and put in place once complete; `If-None-Match: *` only where nothing is, `If-Match` only over that version |
| `DELETE files/{path}` | a file or an empty directory; `?recursive` for one that is not |
| `POST folders/{path}` | a new directory |
| `POST move` `{"from", "to", "overwrite"}` | rename or move, within one mount |

Errors are `{"error": "NotFound", "message": "..."}` with the status code that
fits: `400` for a path that is none, `403` for no access, `404`, `409` for what
exists already, is missing its parent or is not empty, `503` for a mount whose
disk is not there.

Clients that are no browser send their login with every request, as HTTP
Basic — and only they are challenged for it, so that no browser shows its own
password dialog. Five wrong passwords from an address are free; after that it
waits, doubling up to a quarter of an hour. A request that changes something
is refused when a browser says it comes from another site (`Sec-Fetch-Site`,
`Origin`). Files are shown in the browser only where that runs nothing —
pictures, sound, video, plain text — and always in a sandbox; everything else
is a download.

Sessions live in memory: a restart signs everybody out. They end after 12
hours unused and after 30 days at the latest, and at once when their login is
removed or gets a new password.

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
