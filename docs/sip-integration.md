# SIP-Endpoint-Modus (Modus B) – Planung

Status: **PLANNED (Phase 4)**. `connection.mode = "sip"` wird von der Konfigurationsprüfung derzeit bewusst abgelehnt.

## Ziel

Der Rechner registriert sich per SIP REGISTER selbst als Endgerät der Nebenstelle. Gespräche laufen über Mikrofon und Lautsprecher bzw. Headset. Für Anwendungen bleibt die Schnittstelle gleich: Der SIP-Endpoint wird als weiterer `IPbxProvider` angebunden und liefert dieselben `PbxCallInfo`-Snapshots an `CtiEngine`. TSP, CLI und Plattformadapter bleiben unverändert. Dazu kommen die Fähigkeiten Answer, Hold, Resume und Transfer, weil der Endpoint die SIP-Dialoge selbst besitzt.

## Bibliothekswahl

| Option | Lizenz | Bewertung |
|---|---|---|
| **PJSIP / PJSUA2** | GPLv2 **oder** kommerzielle Lizenz (Teluu) | Ausgereift: REGISTER, INVITE, TLS, SRTP, ICE/STUN/TURN, Opus/G.711/G.722, Gerätewahl. **Für eine proprietäre Verteilung ist die kommerzielle Lizenz nötig.** Empfehlung, falls das Produkt GPL-kompatibel ist oder eine Lizenz erworben wird. |
| baresip / libre | BSD-3-Clause | Kommerziell unproblematisch, gute Codec-Unterstützung, kleinere Community. **Empfohlene Alternative** bei Closed-Source-Verteilung. |
| SIPSorcery (.NET) | BSD-3-Clause, mit projektspezifischer Zusatzbedingung (vor Verwendung prüfen) | Reines .NET, aber Audio und Codecs sind unter Windows aufwendiger. Für den Prototyp geeignet. |
| Eigener SIP-Stack | – | **Abgelehnt** (Fehleranfälligkeit, NAT, Sicherheit) |

Die Entscheidung über Lizenzierung und Distributionsmodell muss vor Beginn von Phase 4 getroffen werden.

## Anforderungen und Umsetzung

| Anforderung | Plan |
|---|---|
| REGISTER inkl. Digest-Auth und Erneuerung | über die Bibliothek; Erneuerung bei `expires/2` |
| INVITE ein und aus, ACK, BYE, CANCEL | über die Bibliothek |
| SDP, Codecs | G.711 (PCMA/PCMU) Pflicht, dazu Opus und G.722 |
| DTMF | RFC 4733, SIP-INFO als Fallback |
| Halten und Fortsetzen | re-INVITE mit `sendonly`/`sendrecv` |
| NAT | rport, STUN, ICE optional |
| TLS und SRTP | SIP/TLS mit Zertifikatsprüfung; SDES-SRTP, wenn die PBX es anbietet |
| Audiogeräte | Gerätelisten über die Bibliothek; Auswahl in der Konfiguration (`sip.inputDevice`, `sip.outputDevice`, `sip.ringDevice`) |
| Zugangsdaten | SIP-Passwort im Credential-Store (DPAPI / Secret Service / Keychain) |

## Registrierungskonflikte

* Im **CTI-Modus wird nie registriert**.
* Vodia erlaubt grundsätzlich mehrere Registrierungen einer Nebenstelle (Tischtelefon und Softphone). Dann klingeln alle Geräte parallel. Wie viele Registrierungen pro Nebenstelle erlaubt sind, ist eine Konfiguration der PBX. Das genaue Limit ist in der gelesenen Dokumentation **nicht nachgewiesen** und wird in Phase 4 geprüft.
* Der Agent verwendet einen eindeutigen User-Agent (`VodiaUniversalCti/<version>`) und eine stabile Instanz-ID (`+sip.instance`). Damit ersetzt eine erneute Registrierung desselben Rechners die alte, statt sie zu vervielfachen.
* Nach einem Wechsel des Modus von SIP zu CTI meldet sich der Agent mit `Expires: 0` ab.
