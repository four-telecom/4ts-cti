# Architektur

## Struktur

Gegenüber dem Vorschlag ist die Struktur leicht vereinfacht. Die Teilmodule von `core/` (call-manager, state-machine, …) sind **Namespaces in einem Assembly** statt eigener Projekte: Sie sind eng gekoppelt und werden immer gemeinsam ausgeliefert. Getrennte Assemblies würden nur Build-Komplexität bringen.

```
core/Vodia.Cti.Core/            PBX-unabhängige Geschäftslogik (.NET 8, plattformneutral)
  Models/                       Normalisierte Typen (CallState, CallSnapshot, PbxCallInfo, Capabilities)
  Calls/                        CallStateMachine, CallManager (Snapshot-Abgleich, Korrelation, Dedup)
  Telephony/                    Rufnummern-Validierung und -Vergleich
  Connection/                   ReconnectPolicy (exponentiell mit Jitter)
  Configuration/                JSON-Konfiguration, Validierung, Ablehnung von Secrets
  Security/                     Credential-Stores (DPAPI / Secret Service / Keychain*), Redactor
  Ipc/                          VCTI/1-Protokoll und Client
  Providers/IPbxProvider.cs     Vertrag für PBX-Adapter (Vodia heute, andere Anlagen später)
  CtiEngine.cs                  Lokale API: dial/answer/hangup/hold/resume/transfer/getCallState/getExtensionStatus
providers/Vodia.Cti.Providers.Vodia/   Vodia-Adapter (REST, WebSocket, Login, Mapping)
agent/Vodia.Cti.Agent/          Hintergrunddienst: Composition Root, IPC-Server, Datei-Logging
apps/Vodia.Cti.Cli/             Konfiguration, Diagnose, Steuerung, tel:-Handler (DE/EN)
platforms/windows/tapi-tsp/     Native TSP-DLL (C++17)
platforms/windows/installer/    WiX-MSI + vodia-tspsetup (lineAddProvider)
platforms/linux/                systemd-Unit, tel:-Desktop-Datei
tests/unit/                     xUnit: Unit-, Mock-Integrations- und IPC-Tests
tests/mock-pbx/                 Mock-Vodia-PBX (ASP.NET Core, nur Loopback)
tests/windows-tapi/             tapitest (TAPI-2.x-App), Codec-Test (C++)
```
\* Keychain: Phase 5

## Schichten und Abhängigkeiten

```
          ┌─────────── Plattformadapter ────────────┐
          │ vodiacti.tsp (C++)   CLI   (D-Bus, macOS)│
          └──────┬───────────────────┬──────────────┘
                 │ VCTI/1 (Pipe/UDS) │
          ┌──────▼───────────────────▼──────┐
          │ Agent: VctiServer, AgentRuntime │
          └──────────────┬──────────────────┘
          ┌──────────────▼──────────────────┐
          │ Core: CtiEngine → CallManager   │◀── IPbxProvider ──┐
          └─────────────────────────────────┘                   │
                                     VodiaPbxProvider ── VodiaClient (REST) + WebSocket
                                     (später: CstaProvider, SipEndpointProvider, andere PBX)
```

* Der **TSP** ist absichtlich dünn: kein Netzwerk, kein TLS, kein JSON, keine Zugangsdaten. Fällt der Agent aus, kann TapiSrv dadurch nicht abstürzen. Jede Async-Anfrage wird trotzdem genau einmal abgeschlossen.
* **Fähigkeiten** fließen von unten nach oben: `IPbxProvider.Capabilities` → `HELLO`-Antwort → `LINEADDRESSCAPS.dwCallFeatures`. Gemeldet wird nur, was der Adapter tatsächlich kann.
* **Snapshot-Modell:** Vodia sendet mit `call-state` die vollständige Liste der Gespräche. Der `CallManager` gleicht jeden Snapshot ab. Doppelte, verspätete und vertauschte Ereignisse, PBX-Neustarts und Resynchronisierung nach einem Reconnect werden dadurch mit derselben Logik behandelt.

## Nebenläufigkeit

* `CallManager`: ein Zustands-Lock und ein Benachrichtigungs-Lock. Benachrichtigungen gehen in Sequenzreihenfolge raus, außerhalb des Zustands-Locks.
* `VodiaPbxProvider`: eine Verbindungsschleife (Login → Resync → WebSocket/Polling → Back-off). Heartbeat und Empfang laufen parallel. Ein Epoch-Zähler verhindert, dass ein veralteter REST-Snapshot einen neueren Push überschreibt.
* `VctiServer`: eine Sitzung pro Client, Befehle laufen nebenläufig (HANGUP wartet nicht auf DIAL), Schreiben ist pro Sitzung serialisiert.
* TSP: ein rekursives Mutex. Der IPC-Reader-Thread ruft `LINEEVENT` und `ASYNC_COMPLETION` auf. TAPI-Callbacks stellen die Nachrichten nur in eine Warteschlange.

## Erweiterbarkeit

* **Andere PBX:** `IPbxProvider` implementieren und in `AgentRuntime` auswählen. Core, IPC und TSP bleiben unverändert.
* **Mehrere Nebenstellen:** Das Protokoll trägt bereits `lineId`. Für das MVP gibt es eine Leitung. Später kommt eine Engine pro Leitung, und `TSPI_providerEnumDevices` meldet n Leitungen.
* **Modus B:** `SipEndpointProvider : IPbxProvider` (siehe [docs/sip-integration.md](docs/sip-integration.md)).

## Plattformen

| Plattform | Agent | Lokale Schnittstelle | Integration |
|---|---|---|---|
| Windows | Dienst `VodiaCtiAgent` (LocalService) | Named Pipes `VodiaCti.Tsp.v1`, `VodiaCti.Control.v1` | TAPI-TSP, CLI, tel:-Handler (PLANNED: Registrierung im MSI) |
| Linux | systemd-User-Unit | `$XDG_RUNTIME_DIR/vodia-cti/control.sock` (0600) | CLI, tel:-Desktop-Datei; D-Bus und Benachrichtigungen PLANNED |
| macOS | launchd-Agent (PLANNED) | Unix-Socket | Menüleiste, tel:, Keychain: PLANNED |

TAPI existiert nur unter Windows. Für Linux und macOS wird **kein** Pseudo-TAPI-Treiber gebaut.
