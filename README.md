# TimeVault 🕘🔒

Zálohovací aplikace pro Windows. Běží jako **služba na pozadí** (i když nikdo není přihlášený), má **ikonu v liště** s rychlým přehledem a zálohuje vybrané složky na **síťový disk (SMB/NAS), USB disk, SFTP, S3 (AWS, Backblaze B2, R2, MinIO), WebDAV (Nextcloud) nebo do cloudu přes rclone (Google Drive, OneDrive, Dropbox…)** – i na víc cílů najednou – podle plánu a podmínek, které si nastavíš.

U každé složky si vybereš režim:

| Režim | Co dělá | Kdy se hodí |
|---|---|---|
| **Zrcadlo** | Obyčejná kopie – na cíli jsou normální soubory, jen poslední stav. | Fotky, hudba, věci, kde stačí „mít to i jinde“. |
| **Časová linka** | Každá záloha je bod v čase. Uloží se jen to, co se změnilo (deduplikace + komprese), ale u každé zálohy vidíš, **jak složka vypadala**, co přibylo/změnilo se/zmizelo, a můžeš se vrátit **o X záloh zpět**. | Projekty, dokumenty, škola, CAD. |

## Funkce

- **Co, kam, jak často** – libovolně úloh (složka → cíl), každá s vlastním plánem: ručně / každých N minut / denně v čas / vybrané dny v týdnu. Zmeškanou zálohu (PC bylo vypnuté) udělá hned po zapnutí.
- **Podmínky**, kdy smí záloha běžet (jinak počká a zkusí to znovu):
  - jen na nabíječce / minimální stav baterie,
  - jen v časovém okně (např. 22:00–06:00),
  - jen když nejsi u počítače N minut,
  - ne když běží zvolené programy (Fusion360, hry…),
  - cíl musí být dostupný (doma na síti) – jinak se zkusí znovu.
- **Časová linka** – seznam záloh s počtem souborů, velikostí a změnami; procházení obsahu libovolné zálohy; seznam změn proti předchozí; **historie konkrétního souboru** napříč zálohami; obnova souboru/složky/celé zálohy na původní místo nebo jinam (přepsat / ponechat obě verze / přeskočit).
- **Úspora místa** – obsah je rozdělený na bloky (content-defined chunking, ~1 MB), každý blok se uloží jednou a komprimuje (Brotli). Změníš-li kus velkého souboru, uloží se jen změněné bloky. Kopie stejného souboru nezabere nic.
- **Retence** – „pamatovat posledních N záloh“ + volitelně „mazat starší než X dní“ (nejnovější se nesmaže nikdy). Nepotřebné bloky se automaticky uklidí.
- **Bezpečnost dat** – data se zapisují dřív než záznam zálohy, takže přerušená záloha nic nerozbije; každý blok má SHA-256 a při obnově se ověřuje. Zamčené soubory nezastaví zálohu (u časové linky se ponechá předchozí verze).
- **Výjimky** – `node_modules`, `*.tmp`, `Projekty/*/bin`, `**/cache`…
- Heslo k síťovému disku je uložené šifrovaně (DPAPI, jen pro tento počítač) a do UI se nikdy neposílá.

## Instalace

1. Stáhni `TimeVault-Setup-x.y.z.exe` z [Releases](../../releases) (nebo z artefaktů posledního buildu v Actions).
2. Nainstaluj (potřebuje admin – registruje službu `TimeVault`).
3. Otevře se okno: **Kam zálohovat** → přidej cíl (např. `\\srac\zalohy\notebook`, uživatel + heslo) → *Otestovat*.
4. **Zálohy** → *Přidat* → vyber složku, režim, plán a podmínky.

Konfigurace, stav a logy: `C:\ProgramData\TimeVault\` (`config.json`, `state.json`, `logs\`).

## Architektura

```
TimeVault.Service.exe   Windows služba (LocalSystem): plánovač, podmínky, zálohy, obnova, SMB přihlášení
        ▲  named pipe "TimeVault.Service.v1" (JSON, jen lokální interaktivní uživatelé)
        ▼
TimeVault.exe           ikona v liště + okno (WPF): nastavení, stav, časová linka, upozornění
TimeVault.Core          sdílená logika (engine, plánování, IPC) – multiplatformní, testy běží i na Linuxu
```

Formát časové linky na cíli (`<cíl>\<podsložka>\`):

```
timevault.json                         značka + verze formátu
objects/ab/ab12…                       bloky dat podle SHA-256 (1 B hlavička R/B + data)
snapshots/20261208-193000.json.gz      záznam zálohy: seznam souborů → bloky
snapshots/20261208-193000.summary.json statistiky pro seznam
lock                                   zámek během zálohy
```

## Vývoj

```bash
dotnet test tests/TimeVault.Core.Tests     # běží i na Linuxu
dotnet build                               # Service + Tray se dají přeložit i na Linuxu (EnableWindowsTargeting)
```

Build instalátoru dělá GitHub Actions (`.github/workflows/build.yml`) na `windows-latest`; tag `v*` vytvoří Release.

## Novinky ve verzi 2

- Moderní Fluent rozhraní (světlý/tmavý režim), přehled s grafem aktivity a místem na cílech, historie běhů.
- Panel nad ikonou v liště: stav všech záloh, průběh a rychlost, místo na cílech, Zálohovat vše / Pozastavit.
- Cíle: SMB, USB disk (pozná se podle ID, ne písmene), SFTP, S3, WebDAV, rclone (70+ cloudů); omezení rychlosti; víc cílů pro jednu zálohu (pravidlo 3-2-1).
- Šifrování AES-256-GCM heslem (i názvy souborů), změna hesla.
- Stínové kopie (VSS) – zálohují se i otevřené/zamčené soubory.
- Pravidelná kontrola integrity záloh, chytré uchovávání (posledních N + denní/týdenní/měsíční/roční), popisky záloh.
- Zrcadlo s archivem smazaných souborů, spuštění po připojení USB disku, nezálohovat na mobilních datech, příkazy před/po záloze.
- Průzkumník: pravý klik → „TimeVault – historie verzí“. Export/import nastavení, kontrola aktualizací.
- Žádná vyskakovací upozornění – vše v panelu a v okně.

## Plány / nápady

- VSS snapshot (zálohy otevřených souborů typu Outlook PST)
- šifrování záloh heslem
- další cíle: externí disk při připojení, SFTP, cloud
- kontrola integrity záloh na pozadí
