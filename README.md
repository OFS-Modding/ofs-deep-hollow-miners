# Deep Hollow Miners

Adds two physical miners to the Deep Hollow site. They enter through the mine
portal, walk to live ore nodes, play an action animation, and break the actual
server-authoritative node pieces. This is not an Offsite Contract simulation.

Requires `ofs.deep-hollow`.

Workers are local NPC instances driven by a small movement/mining state
machine. Each worker reserves a different live node and uses the SDK's
server-authoritative piece-break operation. Multiplayer is intentionally
disabled until NPC replication is implemented and tested.

## Build

```powershell
./eng/verify.ps1
```

The script downloads the pinned OFS SDK package, verifies its SHA-256 digest,
and writes the mod files to `artifacts/dist`.

Licensed under the MIT License.
