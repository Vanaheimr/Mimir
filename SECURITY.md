# Security Policy

We take security very seriously and continuously review security vulnerabilities within the code, aiming to provide fixes in a timely manner.

## Supported Versions

There are no releases yet: fixes go into the current state of the default branch, and nowhere else.

## Reporting Security Vulnerabilities

Please **do not** report security vulnerabilities through public GitHub issues.

Instead, report them privately:

- **Email:** github@graphdefined.com

Please include a clear description of the issue, steps to reproduce (or a proof of concept), and the affected part - the HTTP API, the web frontend, WebDAV, SFTP, links and letter boxes, replication, or the sync client library - so we can investigate and coordinate a fix before public disclosure. Please leave out real passwords, keys, tokens and links.

Mimir is built on [Styx](https://github.com/Vanaheimr/Styx) and [Hermod](https://github.com/Vanaheimr/Hermod) - HTTP, TLS, SSH and WebAuthn. If you are not sure where an issue belongs, report it here.
