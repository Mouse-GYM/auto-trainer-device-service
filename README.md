# Autotrainer API: Local API Service

The local API service is a bridge between the core acquisition application and "remote" clients (where remote
could include a local web view that is not the core application user interface).

The messaging interfaces on the core application (via the Python `auto-trainer-api` package) are not confined to the
local machine.  If a central service is used to proxy for multiple devices, running this service may be optional.

The intent of the service is to be lightweight, support containerization for simple deployment with other
support infrastructure, and provide services via standard interfaces (REST, GraphQL, WebSocket, etc.).

A number of common options are potentially well-suited for this task including FastApi/Flask (Python),
node.js (JavaScript), ASP.NET Core (C#), and others.

Given the lightweight nature of this service, making a change at later time should be relatively easy.  The current
choice is use ASP.NET Core with C# due to:

* The small number of 3rd-party dependencies needed for core functionality as compared to node and many Python frameworks
* Smaller containerization profile (depending on choices in other frameworks)
* Simple integration and support for long-running background services
* Type safety and other language features

Some of these elements are less applicable with the most recent versions of the other languages and frameworks at the
time this service originated. However, requiring those most recent versions is a constraint that is difficult or not
possible to meet on the target hardware at this time.

## Loading Historical Events

The producer writes every event to hourly files, `<data root>/<yyyyMMdd>/<device id>/<yyyyMMdd>_<device id>_hHH_events.csv`,
as well as sending it over RPC. A load reads one completed device-local day of those files and records every event
the service persists exactly as if it had arrived over RPC, through the same recording code. It never changes the
live device model or sends SignalR messages.

- **Nightly job.** `load-events` runs daily at 11:00 UTC (04:00 MST, 05:00 MDT) and loads the previous device-local
  day.
- **Endpoint.** `POST /device/eventloads` with `{ "day": "yyyy-MM-dd" }` runs a load and returns its result. From
  outside the container it needs a token with `DeviceControl`.
- **Command.** Inside the container, the command calls the endpoint on the local admin port 8081, which is bound to
  loopback only and needs no token:

  ```bash
  docker exec <container> dotnet AutoTrainer.Api.dll load-events              # yesterday
  docker exec <container> dotnet AutoTrainer.Api.dll load-events 2026-11-11
  ```

Every caller is refused the current device-local day and later: the running service records those itself.

Sessions are loaded whole, by the day they started on. A session still open at midnight is finished from the next
day's files; a session whose close cannot be found there is not loaded, and the result lists it as unclosed.

The container's `TZ` must be the producer's zone. The load verifies it against `dayStarted` when the files include
one, and refuses the day when they disagree.

Repeating a load is safe: an event already recorded, by an earlier load or live, is not recorded again, and a copy
whose content differs is reported as a conflict rather than overwritten. Each run's outcome and result are saved in
the device database's `EventLoadRun` table.
