# Deep Hollow Onsite Operations

Adds a native **Onsite Operations** application to the factory computer. From
there, the player selects Deep Hollow, an unoccupied owned road vehicle, and
one or two idle hired miners.

The selected employees are reserved through the vanilla `EmployeeManager`.
Physical worker representations board the chosen vehicle, travel to the mine,
walk to live ore nodes, play mining animations, and break the real
server-authoritative node pieces. The crew and vehicle return to their original
factory position when recalled or when their shift target is complete.

Forklifts/Yale vehicles are intentionally excluded. The Golf Car carries one
miner; road trucks carry two. Employees already assigned to a vanilla Offsite
Contract are not offered by the application.

Requires `ofs.deep-hollow` and OFS SDK 0.3.0. Multiplayer remains disabled until
the worker and vehicle operation state is replicated and tested.

## Build

```powershell
./eng/verify.ps1
```

The script downloads the pinned SDK package, verifies its SHA-256 digest, and
writes the release files to `artifacts/dist`.

Licensed under the MIT License.
