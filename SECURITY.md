# Security Policy

[简体中文](SECURITY.zh-CN.md)

## Supported Versions

Security fixes are provided for the current release line:

| Version | Supported |
| --- | --- |
| `0.7.x` (current) | Yes |
| `< 0.7.0` | No |

## Reporting a Vulnerability

If you discover a security issue that could affect player hosts or dedicated servers (such as a Lua sandbox escape, VFS path traversal, malicious multiplayer packet crash/out-of-bounds read/write, or unintended file access):

1. **Do not post exploit details in public GitHub issues or public discussions.**
2. Use the repository's GitHub **Security** tab → **Report a vulnerability** (private vulnerability reporting) to submit details privately.
3. Include the affected mod version/commit, tModLoader version, affected scope (singleplayer / client / dedicated server), minimal reproduction steps, and suggested mitigation if available.

If real credentials, tokens, or private keys are ever accidentally exposed, their owner should revoke and rotate them immediately before contacting maintainers to clean up affected records (editing working-tree files alone does not invalidate leaked secrets).

## Sanitizing Logs, Saves & Screenshots

Before attaching `client.log`, `server.log`, stack traces, or screenshots to a public issue or pull request, please scrub:

- Local OS usernames and home directory paths (replace with `<USER>` or `<SAVE_DIR>`);
- SteamID64, email addresses, public server IPs/ports, session tokens, and private configuration values;
- Personal `.plr` / `.tplr` / `.wld` / `.twld` saves (provide a minimal reproduction on a fresh test world only when strictly needed for diagnosis).
