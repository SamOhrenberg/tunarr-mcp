# Tunarr MCP

An [MCP](https://modelcontextprotocol.io) server for [Tunarr](https://github.com/chrisbenincasa/tunarr), so you can ask Claude
what's on, check on your server, and (soon) build channels and schedules in plain language, from claude.ai on the web,
desktop or mobile, or from Claude Code.

It runs as one small container next to Tunarr. Tunarr stays private on your Docker network; only this server is exposed,
behind its own OAuth 2.1 login.

> **Status: early.** Authentication and deployment are done; library and channel-schedule tools are being added.

## Tools

| Tool | Mode | What it does |
| --- | --- | --- |
| `system_status` | read | Tunarr version, failing health checks, scheduled tasks, how far ahead the guide is built |
| `list_channels` | read | Every channel's number, name and id, and whether it's programmed by hand or by a slot schedule |
| `search_library` | read | Find shows, movies, episodes or filler videos (bumpers, promos) by title, genre or media source |
| `get_show` | read | A show's seasons, or one season's episodes with their ids, for picking specific episodes |
| `list_collections` | read | Custom shows, filler lists and smart collections, with their ids |
| `list_libraries` | read | Each media server's libraries, when they were last scanned, and any scan queued or running |
| `get_custom_show` | read | The programs in a custom show, in order |
| `get_filler_list` | read | The programs in a filler list, and which channels play it |
| `get_channel_schedule` | read | A channel's time-slot or random-slot schedule in plain terms, and its own filler |
| `get_channel_lineup` | read | The programs a channel plays, in order, a page at a time |
| `get_guide` | read | What's on, with clock times, for one channel or all of them; can search for a show ("when is Bluey on next?") and reaches days ahead |
| `preview_schedule` | read | What a time-slot or random-slot schedule would air from now on, without saving it |
| `set_channel_schedule` | write | Save a time-slot or random-slot schedule; Tunarr regenerates the lineup from it |
| `add_to_channel` | write | Append specific episodes or movies to a channel's lineup |
| `remove_from_channel` | write | Take every episode of a show, or every airing of an episode or movie, out of a channel's lineup |
| `create_custom_show` | write | Make a custom show (an ordered list of episodes or movies a schedule slot can play) |
| `update_custom_show` | write | Rename a custom show, add or remove programs, or reorder it |
| `create_filler_list` | write | Make a filler list (bumpers, promos or commercials a schedule plays between programs) |
| `update_filler_list` | write | Rename a filler list, or add or remove programs |
| `set_channel_filler` | write | Choose which filler lists a channel plays in its flex time, with weights and cooldowns |
| `scan_library` | write | Scan one library, one media server or all of them now, to pick up new programs (never changes a channel) |
| `run_task` | write | Run one of Tunarr's background tasks now, such as rebuilding the guide or a backup |
| `undo_last_change` | write | Put a channel (its lineup, schedule or filler), custom show or filler list back the way it was before the last change a tool made |

Every write snapshots the channel, custom show or filler list first, so `undo_last_change` can restore it exactly: a
channel's schedule and lineup, a custom show's or filler list's name and programs (the last 20 changes of each). Undoing
a custom show or filler list the tools created deletes it, unless a channel plays it; there is no other delete. Undo
refuses if the thing was edited some other way since, unless told to force it.

## How it works

- **Embedded OAuth server.** One admin account: password plus a TOTP code from your authenticator app. Clients register
  themselves through [client ID metadata documents](https://datatracker.ietf.org/doc/draft-ietf-oauth-client-id-metadata-document/)
  (what Claude uses) or dynamic client registration, but only with allowed redirect URIs (Claude's, by default), and
  every connection still needs your login and consent. Spent tokens are pruned from its database after 14 days.
- **Read-only by default.** `Tools__Mode=read` registers read tools only; write and destructive tools have to be turned on.
- **Hardened container.** Non-root, no shell, read-only root filesystem, ~80 MB, multi-arch (amd64, arm64).

## Quick start

You need Tunarr and a reverse proxy that terminates TLS (Nginx Proxy Manager, Traefik, Caddy, ...) in Docker, and a
public hostname for this server.

1. **Create the admin credentials.** This asks for a password, then shows a QR code for your authenticator app:

   ```sh
   docker run --rm -it -v ./secrets:/secrets ghcr.io/samohrenberg/tunarr-mcp setup --out /secrets
   ```

2. **Add the service** to your compose file. [`compose.example.yaml`](compose.example.yaml) has a complete, commented
   example. Set `Mcp__PublicUrl` to your public URL, for example `https://mcp.example.com/mcp`.

3. **Point your reverse proxy** at `tunarr-mcp:8080` with TLS. For Nginx Proxy Manager, add this under *Advanced*,
   since MCP streams responses:

   ```nginx
   proxy_buffering off;
   proxy_read_timeout 300s;
   ```

4. **Connect Claude.** In claude.ai: *Customize → Connectors → Add custom connector*, enter your `/mcp` URL and leave the
   OAuth fields empty. In Claude Code: `claude mcp add --transport http tunarr https://mcp.example.com/mcp`.
   Sign in with your password and code when the browser opens.

## Configuration

Environment variables (or `appsettings.json` keys, with `:` instead of `__`). Every secret also accepts a `*File`
variant for Docker secrets.

| Key | Default | Purpose |
| --- | --- | --- |
| `Mcp__PublicUrl` | required | Public URL of the MCP endpoint. The OAuth issuer and metadata URLs derive from it |
| `Tunarr__BaseUrl` | `http://tunarr:8000/api/` | Tunarr's API |
| `Tunarr__BasicAuthUser`, `Tunarr__BasicAuthPassword(File)` | unset | Only if Tunarr has basic auth turned on |
| `Tools__Mode` | `read` | `read`, `write` or `all` |
| `Tools__WritableChannels` | every channel | Comma-separated channel numbers or ids that write tools may change. Custom shows and filler lists aren't covered: in write mode any of them can be edited |
| `Auth__Mode` | `Embedded` | `Embedded`, or `None` for LAN/local testing (also needs `Auth__AllowInsecureNone=true`) |
| `Auth__AdminUser` | required | Admin username |
| `Auth__AdminPasswordHash(File)`, `Auth__TotpSecret(File)` | required | Written by `setup` |
| `Auth__AllowedRedirectUris` | Claude's callbacks | Comma-separated; http loopback entries match any port |
| `Auth__AllowedIpRanges` | unset | Optional comma-separated CIDR allowlist for `/mcp` |
| `Data__Path` | `/data` | SQLite databases (auth, undo history) and keys; mount a volume here |
| `TZ` | UTC | Time zone for times in tool output |

## Development

Requires the .NET 10 SDK.

```sh
dotnet test --solution TunarrMcp.slnx

# Local credentials, then run with auth on (http://localhost:5080/mcp).
# dotnet run starts in the project folder, hence the ../../ path.
dotnet run --project src/TunarrMcp.Server -- setup --out ../../.data/secrets
dotnet run --project src/TunarrMcp.Server

# Or without auth, for working on tools:
dotnet run --project src/TunarrMcp.Server --launch-profile http-noauth
```

Point it at your Tunarr with `dotnet user-secrets --project src/TunarrMcp.Server set "Tunarr:BaseUrl" "http://<host>:8000/api/"`.

## License

[MIT](LICENSE)
