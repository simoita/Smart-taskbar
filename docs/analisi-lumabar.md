# Analisi comparativa Nebula ↔ LumaBar

Data: 29 novembre 2026 · Versione Nebula analizzata: 1.11.1 · LumaBar installata: 1.2.31

Questa analisi risponde a una domanda precisa: **che cosa rende LumaBar più gradevole e più leggero all'uso, e che cosa di quel risultato si può portare dentro Nebula senza copiare codice altrui (che non è pubblico) e senza perdere i punti in cui Nebula è già migliore.**

Non è una recensione: è un audit di prodotto e di architettura, con riferimenti ai file di Nebula, alle misure già registrate nel repository e a quanto è osservabile della controparte.

---

## 1. Metodo, fonti e limiti

**Fonti usate**

| Fonte | Cosa ha dato |
| --- | --- |
| `github.com/Acadbek/lumabar` | README, elenco widget, requisiti, politica di privacy, modello di distribuzione |
| `lumabar.xyz` (home, `/widgets`, `/changelog`, `/guides/liquid-glass-windows`) | Posizionamento, catalogo widget, cronologia dettagliata, note tecniche sul vetro |
| Installazione locale `C:\Program Files\lumabar` e profili `%APPDATA%\com.lumabar.dock`, `%LOCALAPPDATA%\com.lumabar.dock` | Impronta reale su disco, stack tecnologico, modello di persistenza |
| Codice Nebula (36.852 righe C#/XAML, 27 viste) | Cause tecniche dei divari, non solo sintomi |
| `README.md`, `docs/*.md`, `SelfTest.cs` | Prestazioni dichiarate, protocolli di verifica, limiti già noti |

**Limiti dichiarati**

- LumaBar è **software commerciale chiuso**: il repository pubblico contiene solo README e build firmate. Non ho decompilato nulla: le conclusioni sullo stack vengono dai file installati (eseguibile, `WebView2Loader.dll`, profilo `EBWebView`, database SQLite) e dalla documentazione del produttore.
- **Non ho avviato LumaBar** durante l'analisi: sostituisce la taskbar e la sessione desktop può essere in uso. Le sue prestazioni sono quindi **dichiarazioni del produttore e recensioni pubbliche**, non misure mie.
- Il link TikTok fornito (`vm.tiktok.com/ZN8Hg3674/`) non rimanda a LumaBar: apre un video su Claude Code di un altro autore. Non ha aggiunto informazioni.
- Le stime di effort sono di pianificazione (giorni-uomo), non consuntivi.

---

## 2. Verdetto in una tabella

Punteggio 1–10, riferito all'esperienza utente percepita, non alla quantità di codice.

| Asse | Nebula | LumaBar | Chi vince e perché |
| --- | ---: | ---: | --- |
| Leggerezza a riposo | 5 | 9 | LumaBar: un solo renderer, ridisegno solo al cambio, cache restituite |
| Qualità del vetro/materiali | 4 | 9 | LumaBar: rifrazione live; Nebula: sfondo = ritaglio del wallpaper |
| Fedeltà e sicurezza della taskbar | 9 | 7 | Nebula: AppBar vera, watchdog, rollback; LumaBar: auto-hide/hide |
| Affidabilità e recupero | 9 | 7 | Nebula: watchdog + update transazionale + selftest |
| Gestione app e finestre | 6 | 9 | LumaBar: jump list, badge, anteprime live, Win+1…0 |
| Ampiezza widget | 5 | 10 | LumaBar: 109 widget in 13 gruppi |
| Ricerca e comandi | 8 | 8 | Pari: Nebula ha AI e file; LumaBar ha comandi in ogni lingua |
| Personalizzazione | 9 | 7 | Nebula: 19 temi, zone, scala per zona; LumaBar: 6 stili + profili |
| Impostazioni e onboarding | 5 | 8 | LumaBar: poche scelte chiare, suggerimenti, feedback in-app |
| Aggiornamenti | 9 | 8 | Nebula: SHA-256 + rollback verificato; LumaBar: MSI firmato, one-click |
| Privacy | 7 | 8 | Entrambe locali; Nebula però tiene la chiave AI in chiaro |
| Documentazione e prodotto | 3 | 9 | LumaBar: guide, changelog, galleria, recensioni; Nebula: README cronologico |
| Multi-monitor | 9 | 9 | Pari: barre su tutti gli schermi, follow del puntatore |
| Accessibilità e i18n | 4 | n/d | Nebula: solo italiano, nessuna dichiarazione UIA; LumaBar non verificabile |

**Sintesi in una frase:** Nebula è un progetto **più sicuro e più profondo nelle fondamenta** (taskbar, aggiornamenti, temi, ricerca), ma è **più pesante, più opaco e meno rifinito** nel punto che l'utente tocca ogni giorno: la superficie, i widget e le impostazioni. LumaBar vince perché ha **una sola pipeline di rendering, un catalogo di dati vero e un prodotto che si spiega da solo**, non perché abbia un trucco segreto.

---

## 3. LumaBar sotto il cofano

### 3.1 Impronta reale

| Elemento | Valore osservato |
| --- | --- |
| `C:\Program Files\lumabar\lumabar.exe` | 26.236.416 byte (25,0 MiB), PE32+ x64, GUI |
| `WebView2Loader.dll` | 160.320 byte |
| Totale cartella programma | ~26 MB |
| Installazione | MSI per macchina, voce di disinstallazione `MsiExec.exe /X{AC0713A4-…}`, versione 1.2.31 |
| Profilo dati | `%APPDATA%\com.lumabar.dock`: `dock_monitor.json` (122 B), `screentime.db` + WAL, `signals.db` + WAL |
| Profilo rendering | `%LOCALAPPDATA%\com.lumabar.dock\EBWebView` (9,1 MB), `Local Storage\leveldb`, `logs` |

`EBWebView` è il nome del profilo utente di **Microsoft Edge WebView2**. Insieme a `WebView2Loader.dll`, dice che l'interfaccia della dock è **HTML/CSS/JS dentro un host nativo**, non una UI nativa widget per widget. Il changelog lo conferma indirettamente: *"Uses noticeably less memory: one renderer, and caches handed back to Windows when idle"* (0.1.4).

### 3.2 Perché questa architettura sembra "leggera"

Quattro proprietà, tutte riproducibili in qualunque stack:

1. **Un solo compositor.** Tutti i widget sono nodi dello stesso documento. Non esiste una finestra Win32 e un surface di rendering per ogni pannello, come in Nebula.
2. **Invalidazione per contenuto.** *"Widgets redraw only when what they show changes"* (1.0.2). Un orologio che mostra gli stessi minuti non ridisegna nulla.
3. **Riposo del vetro.** *"The glass only redraws while something behind the dock changes, and rests the rest of the time"* (guida Liquid Glass). È un modello a **frame sotto condizione**, non un timer.
4. **Rilascio delle cache.** *"caches handed back to Windows when idle"* (0.1.4), *"gives memory back while a fullscreen game or video covers it"* (1.2.8), *"under a fullscreen game or video the dock stops drawing"* (1.2.11).

Nessuna di queste è una feature visibile: sono **regole di schedulazione**. Ed è esattamente il punto in cui Nebula perde.

### 3.3 Il vetro: che cosa fa davvero LumaBar

La documentazione è esplicita: il vetro *"bends the wallpaper and any window behind the dock … at its rounded edges and softened under the tiles"*, e *"follows what's behind it"* quando una finestra si muove. Per ottenere questo su Windows servono, in un modo o nell'altro:

- cattura del contenuto dietro la barra (desktop duplication o `Windows.Graphics.Capture`);
- un filtro che campiona quella texture con distorsione ai bordi;
- un meccanismo che disegna solo quando la sorgente cambia (dirty rect / occlusione / confronto frame).

È un lavoro serio, ma è **l'unica strada** per un vetro che non sia un finto vetro. Nebula oggi non ci prova nemmeno (vedi §4.3).

### 3.4 Dati e prodotto

- `screentime.db` e `signals.db` sono **SQLite in modalità WAL**: dati locali, transazionali, adatti a serie temporali (tempo per app, segnali/automazioni).
- Layout e preferenze stanno nel **Local Storage** del profilo WebView2: nessun file di configurazione da editare, coerente con *"No skins, no conf files"*.
- Licenza: controllo online, nessun account; aggiornamenti da `latest.json` con installer firmati; build a 32 bit per PC vecchi.
- Prezzo: 5,99 $ una tantum (da 15,99 $), rimborso 14 giorni, aggiornamenti inclusi.

### 3.5 Quello che **non** si può copiare

- Il codice (chiuso) e gli asset.
- Il modello commerciale (licenza, paywall, firma degli installer): non serve a Nebula e cambierebbe la natura del progetto.
- L'ampiezza fine a sé stessa: 109 widget sono un **costo di manutenzione** enorme; molti sono integrazioni cloud che richiedono chiavi e assistenza.

Si possono copiare **idee, architettura e regole di prodotto**, non implementazioni.

---

## 4. Nebula oggi, misurata

### 4.1 Dimensioni e forma

| Metrica | Valore |
| --- | --- |
| C# | 30.479 righe |
| XAML | 6.373 righe, 27 file |
| Totale | 36.852 righe |
| Progetti | 2 (`Nebula`, `Nebula.Watchdog`) |
| Servizi | 33 |
| Progetto di test | **nessuno** (`SelfTest.cs` è un test d'integrazione, non una suite) |
| File più grandi | `DockWindow.xaml.cs` 2.101 · `App.xaml.cs` 2.079 · `SystemIconService` 1.548 · `SelfTest` 1.276 · `ActivityCenter` 1.154 · `IslandWindow.xaml.cs` 1.128 · `SettingsWindow.xaml` 2.445 |
| Pagine Studio | 11 (`simple`, `style`, `dock`, `icons`, `tabs`, `widgets`, `search`, `controls`, `motion`, `behavior`, `info`) |
| Widget nella barra | 33 |
| Temi | 19 |

Questa è già una mappa del problema: **due file da duemila righe** contengono l'avvio e la barra, e **una singola vista XAML da 2.445 righe** contiene tutte le impostazioni.

### 4.2 Prestazioni dichiarate nel repository

Dalla sezione *Prestazioni* del README (profilo 1.5.1, 1920×1080, tema Aurora, 18 s di warm-up):

| Configurazione | CPU (un core) | Memoria privata | Working set |
| --- | ---: | ---: | ---: |
| 1.5.1 idle | **0,2839 %** | **93,16 MB** | **182,74 MB** |
| 1.5.0 pre-ottimizzazioni | 1,1167 % | 108,93 MB | 197,05 MB |
| Baseline dichiarata | 0,7791 % | 97,74 MB | 186,40 MB |
| Dock sola (1.4) | 1,17 % | 98,1 MB | — |
| Pannello widget aperto | 0,47 % | **128,6–130,0 MB** | — |
| Dopo chiusura pannello | — | **129,6 MB** | — |

Due letture importanti:

1. **La barra a riposo consuma ancora ~0,28 % di un core** e ~93 MB privati. Non è "tanto" in assoluto, ma è **il doppio o il triplo** di quanto serve a una barra che non cambia nulla per minuti.
2. **Il pannello widget lascia 129,6 MB anche dopo la chiusura.** Il README lo attribuisce giustamente alla finestra WPF layered e alle cache native. È la prova che l'architettura a finestre separate ha un **pavimento di memoria** che non si libera.

### 4.3 Il vetro di Nebula è un fermo immagine

`Utilities/BackdropFactory.cs` è chiarissimo:

- legge il percorso del wallpaper da `HKCU\Control Panel\Desktop\WallPaper`, con fallback a `C:\Windows\Web\Wallpaper\Windows\img0.jpg`;
- ritaglia il wallpaper sull'aspect della barra;
- lo ridisegna a **110 pixel di larghezza** e lo usa come `ImageBrush`;
- lo mette al 55 % di opacità sotto il gradiente del tema (`DockWindow.xaml`, `Background="{Binding Backdrop}"`).

Conseguenze concrete:

- **Una finestra dietro la barra non si vede mai.** La barra mostra il wallpaper, non ciò che la copre. È il motivo per cui il "vetro" non può rifrangere nulla.
- **Wallpaper a rotazione, Spotlight o strumenti di terze parti** non aggiornano la barra: il percorso nel registro resta quello vecchio o generico, e il fallback `img0.jpg` mostra il wallpaper di Windows.
- Il ritaglio a 110 px è **deliberatamente sfocato**, ma è una sfocatura *statica*: non reagisce a nulla.
- Non c'è `DwmEnableBlurBehindWindow`, `SetWindowCompositionAttribute`, Mica/Acrylic né cattura live: la finestra della dock è `AllowsTransparency="True"` (`DockWindow.xaml`, riga 5), quindi WPF compone un surface layered con trasparenza per-pixel.

**Traduzione:** LumaBar vende "liquidi glass"; Nebula vende un gradiente con il wallpaper in trasparenza. Non sono lo stesso prodotto.

### 4.4 Dove va il tempo della CPU

Timer attivi contemporaneamente (tutti sul dispatcher UI salvo dove indicato):

| Sorgente | Intervallo | Lavoro |
| --- | ---: | --- |
| `DockViewModel._clockTimer` | 1 s | aggiorna ora/data **e ridà i valori a tutti i widget** |
| `DockViewModel._monitorTimer` | 2 s | `SystemMonitor.Update()` + refresh sensori + widget |
| `DockWindow._watchTimer` | 500 ms | follow monitor, fullscreen, AppBar, isola, auto-hide, cursore |
| `ActivityCenter._timer` | 1 s | attività download/copie/archivi/media |
| `WidgetsWindow._timer` | 1 s | pannello widget |
| `WidgetsWindow._networkTimer` | 7 s | rete |
| `TabGroupService._timer` | ~1 s (verificare in codice) | gruppi di schede |
| `App._taskbarGuard` | 1 s | protezione taskbar |
| `App._trackerTimer` | 5 s (eventi) / 1,4 s | riconciliazione finestre |
| `UpdateCoordinator` | 10 min | manifest aggiornamenti |
| `SettingsStore._saveTimer` | 450 ms | debounce salvataggio |

Il difetto non è il singolo timer: è la **somma**. A riposo il processo si sveglia **6–8 volte al secondo**, anche quando nulla sullo schermo è cambiato. LumaBar, per sua stessa descrizione, si sveglia **quando cambia qualcosa**.

### 4.5 Perché la barra "scatta" in alcuni momenti

Cause individuate leggendo il codice:

1. **Icone estratte sul thread UI.** `WindowTracker.Refresh()` enumera le finestre e, per ogni nuova app, chiama `IconExtractor.FromWindow(...)` in modo sincrono. La cache aiuta, ma il primo alt-tab su un'app nuova paga I/O e shell.
2. **Ricostruzione completa al cambio di foreground.** La firma include il foreground: ogni alt-tab cambia la firma e ricostruisce la lista della dock (con tooltip e icone), anche se le finestre sono le stesse.
3. **Enumerazione rete e dischi sul thread UI.** `SystemMonitor.Update()` chiama `NetworkInterface.GetAllNetworkInterfaces()` e `DriveInfo` sul dispatcher, ogni 30 s. Su alcuni PC queste chiamate costano decine di ms.
4. **Polling del fullscreen ogni 2 s** e dell'AppBar ogni 4 s, anche con tutto fermo.
5. **Effetti WPF** (`DropShadowEffect` con `BlurRadius` 24–44) su isola, anteprime e pannello Start. Su una finestra layered questi effetti possono forzare rasterizzazione software del sottoalbero.
6. **Anteprime statiche.** `WindowThumbnail.Capture` usa `PrintWindow` e, se vuoto, `CopyFromScreen`: è uno screenshot, non un'anteprima DWM viva. Costa al momento dell'apertura e invecchia subito.

---

## 5. Confronto asse per asse

### 5.1 Leggerezza e riposo

**Nebula.** Timer multipli, aggiornamenti incondizionati dei widget, nessuna pausa quando la barra è nascosta o coperta da un fullscreen. La memoria del pannello non torna dopo la chiusura.

**LumaBar.** Un renderer, ridisegno su cambiamento, stop del disegno sotto fullscreen, cache restituite, modalità risparmio quando Windows Energy Saver è attivo.

**Divario.** Non è di linguaggio o di framework: è di **politica di schedulazione**. La stessa disciplina si può applicare a WPF senza riscrivere l'app.

**Azione.** Scheduler unico, campionamento in background, gating su visibilità/occlusione, stop dei timer quando la barra è nascosta, rilascio della finestra pannello alla chiusura. Vedi Fase 1.

### 5.2 Qualità del vetro

**Nebula.** Wallpaper ridotto a 110 px sotto un gradiente; nessuna reazione a finestre o animazioni dietro la barra.

**LumaBar.** Cattura del contenuto dietro, distorsione ai bordi, riposo quando la scena è statica; tre stili di vetro (Liquid, iOS, Midnight) più Black/White/Clear.

**Divario.** È il divario **più visibile** e quello che genera il giudizio "sembra vecchio".

**Azione.** Due livelli:
- **Subito:** su Windows 11 usare il backdrop di sistema (Mica/Acrylic) su una finestra **non layered**, con angoli arrotondati DWM; su Windows 10 fallback al gradiente attuale. Costo basso, effetto "materiale" immediato.
- **Dopo:** pipeline di cattura + shader per la rifrazione vera, con pausa automatica. Costo alto (3–6 settimane), ma è l'unico modo per eguagliare LumaBar.

### 5.3 Fedeltà della taskbar

**Nebula.** Registrazione **AppBar** reale (`SHAppBarMessage` con `ABM_QUERYPOS`/`ABM_SETPOS`), verifica dell'area di lavoro con `GetMonitorInfo`, riapplicazione su `ABN_POSCHANGED`, retry quando Explorer si riavvia, **watchdog** che ripristina la barra nativa anche dopo un kill, stato pendente su disco, `--restore-taskbar`. Il README documenta anche i test di rollback.

**LumaBar.** Auto-hide o hide della taskbar, con la promessa "non modifica Windows". Più conservativo, ma **non prenota una striscia AppBar**: le finestre massimizzate possono coprire la dock (il changelog 1.2.11 parla di "maximized apps reach the dock", cioè il contrario della prenotazione).

**Divario.** Qui **Nebula è avanti**, e non va toccato. Chi copia LumaBar alla leggera rischia di perdere la proprietà migliore del progetto.

### 5.4 App e finestre

| Funzione | Nebula | LumaBar |
| --- | --- | --- |
| Fissare app | sì | sì |
| Finestre raggruppate per app | sì | sì |
| Anteprime al passaggio | sì, **statiche** | sì, **live** (1.2.17) |
| Jump list di Windows | **no** | sì (1.2.6) |
| Badge di notifica sull'icona | **no** | sì (1.2.18) |
| Clic centrale = nuova finestra | **no** | sì (1.2.27) |
| `Win+1…0` per le app della dock | **no** | sì (1.2.20) |
| Icone tray sulla dock | **no** | sì (1.2.28) |
| Gruppi/cartelle di app | **no** | sì (1.2.6, 1.2.14) |
| Trascinare un file su un'app per portarla davanti | **no** | sì (1.2.6) |
| Trascinare un'app da Explorer per fissarla | parziale (menu) | sì (1.0.0) |
| Schede delle finestre (feature Nebula) | **sì, unica** | no |
| Menu contestuale ricco | sì (amministratore, apri con, percorso, fissa, disinstalla) | sì + jump list + end task |

**Divario.** LumaBar tratta la dock come **un sostituto completo della taskbar**; Nebula come una barra con menu propri. Le tre mancanze che l'utente sente di più sono **jump list**, **anteprime live** e **`Win+numero`**.

### 5.5 Widget

**Nebula:** 33 widget nella barra, quasi tutti **di sistema o scorciatoie** (orologio, CPU, RAM, disco, batteria, rete, volume, luminosità, media, pannelli Windows). Il pannello ha calendario, statistiche e grafico CPU. Nessun dato esterno, nessuna produttività.

**LumaBar:** 109 widget in 13 gruppi (AI 11, Produttività 10, Finanza 15, Sistema 23, Media 6, Analytics 4, Developer 3, Online 6, Social 4, App e file 7, Meteo 6, Azioni 3, Orologi 11), con schede espandibili, grafici, connessioni a servizi e automazioni.

**Divario.** È un divario di **catalogo**, non di motore: LumaBar ha un modello di widget (dimensione, dati, refresh, card) e ci ha costruito sopra 109 voci. Nebula ha un catalogo piatto di id e un layout nella barra.

**Cosa copiare davvero.** Non i 109 widget: **il modello**. Un widget dovrebbe dichiarare: dimensioni ammesse, provider dati, politica di refresh, stato vuoto/errore, scheda espansa, azione al clic. Con quel modello, i primi dieci widget utili si aggiungono in giorni, non in mesi.

### 5.6 Ricerca e comandi

**Nebula.** Ricerca app, finestre, file, matematica, comandi in italiano, variabili d'ambiente come percorsi, AI opzionale compatibile OpenAI. È **più profonda** di quella di LumaBar su file e AI.

**LumaBar.** Smart Search (1.2.30) e comandi in linguaggio naturale in ogni lingua (1.2.29): "volume 30", "make the dock bigger", "dock to the top". Più *conversazionale*, meno *indicizzata*.

**Divario.** Pari, con pubblici diversi. Nebula dovrebbe però rendere i comandi **scopribili** (suggerimenti mentre si digita) e non solo possibili.

### 5.7 Personalizzazione

**Nebula.** 19 temi, accento personalizzato, 6 preset superficie, 3 zone indipendenti con ordine/scala/spaziatura, finiture vetro/piatto/contorno, forme e stili icona, icone di sistema per-utente, schede con 6 stili.

**LumaBar.** 6 stili, 3 dimensioni, pill o tutta larghezza, raggio squadrato o tondo, spaziatura fino a 24 px, padding, **profili dock** (1.2.25), magnify con velocità, posizione top/bottom.

**Divario.** Nebula ha **più opzioni**, LumaBar ha **profili e preset**. Il problema di Nebula non è la scarsità: è che 11 pagine e decine di controlli non raccontano quali siano le scelte che contano.

### 5.8 Impostazioni e onboarding

**Nebula.** Studio con 11 pagine, XAML monolitico da 2.445 righe, nessuna ricerca nelle impostazioni, nessun "ripristina questa sezione", nessun tour iniziale. `SettingsWindow.xaml.cs` contiene perfino `NormalizeSettingRows()`, che **riscrive l'albero visuale a runtime** per riparare righe con etichette sovrapposte: un sintomo di markup fragile.

**LumaBar.** Poche scelte, suggerimenti informativi su ogni impostazione (1.2.13), widget picker con anteprime e navigazione da tastiera, feedback in-app con screenshot e registrazioni, "What's new" nell'avviso di aggiornamento.

**Divario.** È il divario che fa dire "funziona male" anche quando il codice è corretto: **l'utente non sa dove mettere le mani**.

### 5.9 Affidabilità e recupero

**Nebula.** Watchdog separato, preflight prima di nascondere la taskbar, verifica AppBar, ripristino dopo kill, stato pendente, rollback degli aggiornamenti con `RunOnce`, soppressione dei pacchetti guasti, singola istanza con takeover delle build vecchie. È il reparto **migliore** del progetto.

**LumaBar.** Auto-hide non invasivo, installer firmati, aggiornamento one-click. Il modello "non modifico Windows" è più rassicurante, ma non prenota spazio e non ha (documentato) un watchdog equivalente.

**Divario.** Nebula avanti. Da conservare come vincolo di progetto: **nessuna feature nuova deve indebolire il ripristino**.

### 5.10 Aggiornamenti e distribuzione

**Nebula.** Manifest GitHub, SHA-256, staging, conferma post-avvio, rollback, `failed-update.json`, Setup Inno + ZIP portatile, build self-contained.

**LumaBar.** MSI per macchina, installer firmati con chiave dell'updater, `latest.json`, aggiornamento dentro un toast, build 32-bit.

**Divario.** Pari. Nebula è più robusta nel rollback; LumaBar è più curata nella **presentazione** dell'aggiornamento (note, "what's new", progresso nel toast).

### 5.11 Privacy e sicurezza

**Nebula.** Tutto locale, nessuna telemetria. **Ma**: la chiave AI è salvata in chiaro in `settings.json` (`AppSettings.SmartAiKey`), e l'endpoint AI è configurabile anche in HTTP. Chi legge quel file — un backup, un sync, un malware per-utente — legge la chiave.

**LumaBar.** Nessun account, nessun server, nessuna telemetria; solo controllo licenza e widget accesi; letture read-only delle sessioni AI.

**Divario.** LumaBar è più rigorosa nella postura. La correzione minima per Nebula: **DPAPI** per la chiave e **HTTPS obbligatorio** (eccezione loopback per i test).

### 5.12 Accessibilità e internazionalizzazione

**Nebula.** Solo italiano, nessuna dichiarazione di supporto UI Automation, testi piccoli (9,5–10,5 pt) in alcune zone, contrasto calcolato con `EnsureContrast` (buono) ma nessun audit con screen reader.

**LumaBar.** Interfaccia in più lingue (le recensioni citano utenti non anglofoni), build 32-bit per PC vecchi, suggerimenti testuali su ogni controllo. Non ho potuto verificare UIA.

**Divario.** Nebula dovrebbe almeno: nomi accessibili su icone e pulsanti, focus visibile, scala testo, e una verifica con Narrator. È lavoro a basso costo e alto impatto.

### 5.13 Documentazione e prodotto

**Nebula.** README di 358 righe con **oltre 30 paragrafi "Novità"** in ordine cronologico e incoerente (1.2 compare dopo 1.7.9), 8 documenti tecnici, nessun changelog separato, nessuna landing, nessuna guida utente per attività ("come sposto la barra in alto", "come raggruppo le finestre").

**LumaBar.** Home orientata al beneficio, galleria di 109 widget, changelog leggibile, guide SEO per ogni esigenza, FAQ, recensioni, roadmap.

**Divario.** Enorme, e **indipendente dal codice**. Un README cronologico non è un manuale: è un diario.

---

## 6. I difetti concreti di Nebula

Priorità = impatto percepito × frequenza. Stime di pianificazione.

| # | Sintomo | Causa nel codice | Correzione | Impatto | Rischio | Stima |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | Il vetro non rifrange nulla; con una finestra dietro sembra un wallpaper | `BackdropFactory` (ritaglio 110 px del wallpaper) + finestra layered | Backdrop DWM su Win11 + fallback; poi cattura live | Altissimo | Medio | 3–5 g |
| 2 | La barra "scatta" al primo alt-tab su un'app nuova | Icone estratte sul thread UI in `WindowTracker.Refresh` | estrazione asincrona + cache per hwnd | Alto | Basso | 1–2 g |
| 3 | Ricostruzione completa a ogni cambio di foreground | firma che include il foreground | aggiornare solo `IsActive`, non ricostruire | Alto | Basso | 1 g |
| 4 | Consumo a riposo ~0,28 % di core | 6–8 timer/s, widget rinfrescati sempre | scheduler unico + gating su cambi | Alto | Medio | 3–5 g |
| 5 | Memoria che non torna dopo il pannello | finestra WPF layered persistente (129,6 MB) | distruggere la finestra alla chiusura o riusare un solo surface | Alto | Medio | 2–4 g |
| 6 | Micro-freeze periodici | rete/dischi enumerati sul dispatcher | sampler in background + snapshot | Medio | Basso | 1–2 g |
| 7 | Fullscreen rilevato con ritardo fino a 2 s | polling `_watchTimer` | hook su foreground/location change | Medio | Basso | 1–2 g |
| 8 | Anteprime finestre vecchie | `WindowThumbnail` = `PrintWindow`/`CopyFromScreen` | `DwmRegisterThumbnail` live | Alto | Medio | 2–3 g |
| 9 | Impostazioni difficili da orientarsi | 11 pagine, 2.445 righe XAML, nessuna ricerca | split in UserControl + ricerca + reset sezione | Alto | Basso | 4–6 g |
| 10 | Righe impostazioni sovrapposte | markup eterogeneo + patch a runtime | riga dichiarativa unica | Medio | Basso | 2 g |
| 11 | Manca la jump list di Windows | nessuna integrazione `IContextMenu`/`SHGetFileInfo` | menu shell reale sull'icona | Alto | Medio | 3–4 g |
| 12 | Manca `Win+1…0` | nessun hook numerico | registrazione hotkey + mappa dock | Medio | Basso | 1 g |
| 13 | Chiave AI in chiaro | `SmartAiKey` in `settings.json` | DPAPI + HTTPS obbligatorio | Alto (sicurezza) | Basso | 1 g |
| 14 | Nessun profilo di layout | una sola configurazione globale | profili nominati + switch | Medio | Basso | 2–3 g |
| 15 | README illeggibile come manuale | "Novità" accumulati | `CHANGELOG.md` + README landing | Medio | Nullo | 1 g |
| 16 | Nessuna rete di sicurezza sul codice | nessun progetto di test | test su migrazione settings, contrasto, geometria | Medio | Nullo | 2–3 g |
| 17 | Primo avvio senza spiegazione | nessun onboarding | 3 passi + "ripristina taskbar" in evidenza | Alto | Basso | 2 g |
| 18 | Nessun modo di segnalare un problema | nessun feedback in-app | "esporta diagnostica" (log + versione + impostazioni oscurate) | Medio | Basso | 1–2 g |

---

## 7. Cosa vale la pena copiare (e cosa no)

### Da copiare

1. **Un solo scheduler con gating sul cambiamento.** È la lezione più importante e la meno costosa.
2. **Il modello di widget** (dimensioni, provider, refresh, stato vuoto, scheda), non i 109 widget.
3. **Il vetro fatto sul serio**, a livelli: backdrop di sistema subito, rifrazione dopo.
4. **Le interazioni da taskbar vera**: jump list, anteprime live, `Win+1…0`, clic centrale, badge, tray sulla dock.
5. **Profili di layout** e preset comprensibili.
6. **Impostazioni che si spiegano**: ricerca, suggerimenti, reset di sezione.
7. **Un changelog leggibile** e una guida per attività.
8. **Il feedback in-app** con diagnostica allegata.
9. **La disciplina di rilascio**: aggiornamenti frequenti e piccoli, con note chiare.

### Da non copiare

1. Il codice (chiuso) e gli asset.
2. La licenza/paywall: cambierebbe il progetto.
3. La corsa ai 109 widget: manutenzione insostenibile per un autore singolo.
4. Le integrazioni cloud come requisito: Nebula deve restare utile **senza account**.
5. La riscrittura in WebView2: 6–10 settimane, doppio runtime, e si perderebbero AppBar/watchdog/icone di sistema. Il guadagno si può ottenere con DWM + cattura mirata.
6. L'abbandono della prenotazione AppBar: è il vantaggio competitivo di Nebula.

---

## 8. Roadmap consigliata

### Fase 0 — Misurare (2–3 giorni)

- Baseline riproducibile: CPU, memoria privata, working set, avvio, stall UI.
- Profilo "idle" e profilo "pannello aperto", 3 ripetizioni, mediana.
- Registrare i numeri in `docs/prestazioni.md`, non solo nel README.

**Criterio di uscita:** esistono numeri di partenza confrontabili con quelli di LumaBar dichiarati.

### Fase 1 — Fermare il sanguinamento (2 settimane)

- Scheduler unico con cadenze dichiarative (1 s, 2 s, 30 s) e **stop quando la barra è nascosta/coperta**.
- Sensori (rete, dischi, batteria, volume) campionati in background, mai sul dispatcher.
- Icone estratte in modo asincrono, con cache per finestra.
- Refresh della dock **incrementale**: il foreground non ricostruisce la lista.
- Fullscreen guidato da eventi, non da polling a 2 s.
- Pannello widget distrutto alla chiusura (o surface unico) e memoria restituita.
- Chiave AI con DPAPI e HTTPS obbligatorio.

**Criteri di accettazione (mediana, 1920×1080, animazioni attive, pannello chiuso):**

| Metrica | Ora | Obiettivo |
| --- | ---: | ---: |
| CPU idle (un core) | 0,2839 % | **≤ 0,15 %** |
| Memoria privata dock | 93,16 MB | **≤ 75 MB** |
| Working set | 182,74 MB | **≤ 140 MB** |
| Memoria dopo chiusura pannello | 129,6 MB | **≤ 100 MB** |
| Stall UI > 100 ms in 10 min | non misurato | **0** |
| Avvio a primo frame (warm) | non misurato | **≤ 700 ms** |

### Fase 2 — Materiali e interazioni (3–4 settimane)

- Backdrop DWM (Mica/Acrylic) su finestra non layered, angoli DWM, fallback Win10.
- Anteprime live con `DwmRegisterThumbnail`.
- Jump list shell, `Win+1…0`, clic centrale, badge, tray sulla dock, drag file → app.
- Profili di layout e preset.
- Onboarding in 3 passi.

**Criterio di uscita:** una prova affiancata con LumaBar sulla stessa macchina non mostra più un divario evidente di "materiale" e di gesti.

### Fase 3 — Piattaforma widget (4–8 settimane)

- Contratto widget (size class, provider, refresh, stato, card, azione).
- Primi 10 widget ad alto valore: Screen Time locale, calendario ICS, meteo, cose da fare, note, pomodoro, top CPU/RAM, temperatura, volume per app, limiti AI dalle sessioni locali.
- Picker con anteprime, categorie, ricerca e tastiera.

**Criterio di uscita:** aggiungere un widget richiede **un file + una voce di catalogo**, non modifiche alla dock.

### Fase 4 — Prodotto (continuo)

- `CHANGELOG.md`, README landing, guide per attività.
- Ricerca nelle impostazioni, reset di sezione, suggerimenti.
- Diagnostica esportabile.
- Test unitari sulle parti pure.

---

## 9. Piano di misura

**Strumenti**

- CPU e memoria: `Get-Counter '\Process(Nebula)\% Processor Time'`, `Get-Process Nebula | Select PrivateMemorySize64,WorkingSet64`.
- Stall UI: ETW `Microsoft-Windows-Win32k` + `wpr -start CPU`, analisi con WPA; in alternativa un watchdog interno che registra `Dispatcher` bloccato > 50 ms.
- Frame: PresentMon per il frame time durante animazioni e hover.
- Avvio: `Measure-Command { Start-Process Nebula.exe }` non basta; serve il tempo fino al primo frame, da log dedicato.
- Memoria del pannello: misura prima, durante, 5 s e 60 s dopo la chiusura.

**Protocollo**

1. Stesso tema, stessi widget, animazioni attive, un monitor, 1920×1080.
2. 18 s di warm-up, poi 60 s di misura.
3. Tre ripetizioni, mediana.
4. Poi: pannello aperto 120 s; 20 alt-tab; video 4K fullscreen 60 s; ritorno.
5. Confronto con la baseline salvata, non con ricordi.

**Soglie di regressione:** +10 % CPU idle o +8 MB privati bloccano la release.

---

## 10. Appendice A — Matrice funzioni

| Funzione | Nebula | LumaBar |
| --- | :---: | :---: |
| Barra in alto / in basso | sì | sì |
| Barra a tutta larghezza | sì | sì |
| Forma a pillola | sì | sì |
| Prenotazione AppBar | **sì** | no |
| Auto-hide | sì | sì |
| Pausa sotto fullscreen | nasconde la barra | **smette di disegnare** |
| Barre su tutti i monitor | sì | sì |
| Dock che segue il puntatore | sì | sì |
| Profili di layout | no | sì |
| Zone indipendenti | **sì (3)** | no |
| Ingrandimento al passaggio | sì | sì + velocità |
| Dimensione icone | sì | sì |
| Spaziatura / padding | sì | sì fino a 24 px |
| Raggio angoli | sì | sì (tondo/quadrato) |
| Temi | **19** | 6 stili |
| Vetro con rifrazione | no | **sì** |
| Jump list | no | sì |
| Badge | no | sì |
| Clic centrale nuova finestra | no | sì |
| `Win+1…0` | no | sì |
| Icone tray sulla dock | no | sì |
| Gruppi/cartelle di app | no | sì |
| Trascina file su app | no | sì |
| Anteprime live | no | sì |
| Schede delle finestre | **sì** | no |
| Ricerca app | sì | sì |
| Ricerca file | **sì** | no (solo percorsi) |
| Comandi in linguaggio naturale | sì (italiano) | sì (ogni lingua) |
| AI | **sì (opzionale)** | no |
| Screen Time | no | sì |
| Calendario / ICS | parziale | sì |
| Meteo | no | sì |
| Cose da fare / note / pomodoro | no | sì |
| Media e volume | sì | sì |
| Volume per app | no | sì |
| Luminosità | sì | sì |
| Non disturbare | no | sì |
| Storage multi-disco | solo sistema | sì |
| Temperatura CPU | no | sì |
| Top CPU / RAM | no | sì |
| Limiti AI | no | sì |
| Finanza / social / analytics | no | sì |
| Aggiornamento automatico | sì | sì |
| Rollback verificato | **sì** | n/d |
| Watchdog taskbar | **sì** | n/d |
| Build portatile | sì | no (MSI) |
| 32-bit | no | sì |
| Licenza | gratuita | 5,99 $ |

---

## 11. Appendice B — Mappa dei file caldi

| File | Ruolo | Perché conta |
| --- | --- | --- |
| `App.xaml.cs` (2.079) | avvio, timer, ciclo di vita | punto unico in cui introdurre lo scheduler |
| `Views/DockWindow.xaml(.cs)` (512 + 2.101) | superficie barra, layer, AppBar, auto-hide | vetro e polling |
| `ViewModels/DockViewModel.cs` (862) | metriche, timer, widget | refresh incondizionato |
| `Services/WindowTracker.cs` (535) | finestre e icone | scatti su alt-tab |
| `Services/SystemMonitor.cs` (269) | sensori | enumerazioni sul dispatcher |
| `Services/TaskbarAppBar.cs` (283) | prenotazione | da non toccare |
| `Services/NativeTaskbar.cs` (559) | hide + watchdog | da non toccare |
| `Views/SettingsWindow.xaml` (2.445) | impostazioni | monolite |
| `Utilities/BackdropFactory.cs` | finto vetro | sostituibile |
| `Services/WindowThumbnail.cs` | anteprime statiche | sostituibile con DWM |
| `Models/AppSettings.cs` (711) | modello impostazioni | chiave AI, profili |
| `Services/UpdateCoordinator.cs` | polling aggiornamenti | cadenza e note |

---

## 12. Conclusione operativa

Nebula non ha bisogno di diventare LumaBar. Ha bisogno di **smettere di fare lavoro inutile** e di **finire il prodotto nei tre punti in cui l'utente lo giudica**: la superficie (vetro), i widget (contenuto) e le impostazioni (chiarezza).

La parte difficile — taskbar vera, watchdog, aggiornamenti transazionali, icone di sistema, ricerca con AI, 19 temi — **Nebula ce l'ha già** e LumaBar non la mostra. La parte che manca è più semplice e più visibile: **una sola pipeline che si muove solo quando serve**, un materiale credibile, dieci widget che servono davvero, e un'interfaccia che spiega se stessa.

Se si dovesse scegliere **una sola cosa** da fare per prima, sarebbe la Fase 1: da sola sposta il giudizio "non è ottimizzato" più di qualunque widget nuovo.
