# Widget, controlli rapidi e ricerca

Nebula usa le superfici già presenti nella dock, non processi o finestre WPF aggiuntive:

- **Widget**, **Controlli rapidi** e **Rete** condividono la stessa `WidgetsWindow` con tre schede. Aprendo una scheda si riusa la finestra già creata; chiudendola si fermano timer e risorse della scheda.
- **Ricerca** usa la `LauncherWindow` esistente. Cerca app del menu Start e, se attivo, finestre aperte tramite `WindowTracker`.
- **Start** (tasto Windows) usa un solo `StartPanelWindow`, creato in anticipo con `DispatcherPriority.ApplicationIdle` e poi riusato: alla chiusura viene nascosto, non distrutto. È una scheda piena 790×640 senza cornice scura, con intestazione e orologio, campo di ricerca unico, due colonne (fissate a sinistra; consigliati e strumenti a destra) e piede con utente e alimentazione; sugli schermi più piccoli si riduce in proporzione per restare nell'area di lavoro. A ogni apertura torna al centro dello schermo attivo, sopra ogni altra finestra (anche *topmost*), con la ricerca vuota e il fuoco già nel campo, prima che parta l'animazione; se il fuoco non fosse ancora arrivato, il primo tasto premuto lo porta nella ricerca invece di perdersi. L'ingresso è una dissolvenza breve con salita e scala morbide, senza rimbalzi né icone in ritardo.
- Tutte le superfici leggono lo stesso `settings.json` in `%APPDATA%\Nebula` e reagiscono dal vivo alle modifiche dello studio.

## Aprire le superfici

| Superficie | Dalla dock | Dallo studio | Scorciatoia |
| --- | --- | --- | --- |
| Widget | icona **Widget** | **Widget → Apri pannello widget** | `Ctrl+Alt+W` |
| Controlli rapidi | icona **Controlli rapidi** | **Controlli → Apri controlli rapidi** | — |
| Rete | widget **Wi-Fi**, **Bluetooth** o **Rete** | **Controlli → Apri controlli rapidi** | — |
| Ricerca | campo **Cerca o chiedi…** nella dock | **Ricerca → Apri ricerca** | `Ctrl+Alt+Spazio` |

Le icone della dock compaiono solo se la superficie è attiva. Il menu contestuale della dock offre le stesse voci. `Esc` chiude il pannello o la ricerca; un clic fuori dalla ricerca la chiude.

## Preset superficie

In **Studio → Stile → PRESET SUPERFICI** ci sono sei pulsanti: **Vetro**, **Minimal**, **Netto**, **Soft**, **Mono** e **Materiale** (gli id salvati restano `glass`, `minimal`, `neon`, `soft`, `mono`, `liquid`). Il preset scelto viene salvato in `SurfaceStyle` e applicato dal vivo alle tre superfici, anche se sono già aperte. Le schede non vengono ridisegnate da questi pulsanti; lo stile delle schede resta indipendente. Tutti i preset usano superfici piene, contorni neutri a filo e nessun alone: cambiano raggio, densità e profondità. Dettagli e scala completa in [design-materiale.md](design-materiale.md).

| Preset | Card / interna | Risultato / controllo | Slider | Tipografia |
| --- | --- | --- | --- | --- |
| Vetro | 20 / 14 px | 10 / 10 px | 4 px, pomello 16 px | variable, titoli semibold |
| Minimal | 14 / 10 px | 8 / 8 px | 3 px, pomello 14 px | variable, titoli semibold |
| Netto | 16 / 12 px | 10 / 10 px | 4 px, pomello 16 px | variable, titoli bold |
| Soft | 24 / 16 px | 12 / 12 px | 5 px, pomello 18 px | variable, titoli semibold |
| Mono | 10 / 8 px | 6 / 6 px | 3 px, pomello 14 px | variable, titoli semibold |
| Materiale | 24 / 16 px | 12 / 12 px | 4 px, pomello 18 px | variable, titoli semibold |

Il preset cambia anche sfondo, bordo, padding, spessore del bordo e peso del titolo. Widget, controlli rapidi e ricerca usano le stesse risorse dinamiche `S.*`: non serve riaprirli. La tabella qui sopra descrive i valori impostati da `ThemeEngine.ApplySurfaceResources`; le famiglie e le dimensioni dei font sono risorse dinamiche, non valori duplicati nelle singole viste.

Con **Animazioni fluide** disattivato, l'apertura di widget e ricerca non avvia fade o slide; con l'interruttore riattivato le transizioni tornano. Il grafico CPU viene fermato quando il pannello passa ai controlli; la scheda Rete aggiorna lo stato delle radio ogni 7 secondi e le reti Wi-Fi al massimo ogni 15 secondi, per non forzare una scansione continua (se manca la Posizione riprova a ogni giro, così le reti compaiono appena viene attivata).

Le superfici non hanno più una cornice esterna: finestra e scheda condividono lo stesso sfondo `S.CardBg`, la scheda riempie la finestra e il campo di ricerca usa lo stile `SearchInput` senza bordo né sfondo propri, quindi non compare un secondo riquadro quando prende il fuoco.

## Widget

La scheda **Widget** mostra la striscia dei widget scelti dal catalogo, oltre a orologio, data, statistiche CPU/RAM, batteria (se presente) e grafico CPU. Il catalogo contiene 33 widget; ogni widget si attiva o disattiva in **Studio → Widget** e la striscia si aggiorna senza chiudere il pannello. Nella stessa riga il pulsante **Icona/Espanso** decide se il widget mostra il valore completo o solo il glifo; i widget espansi si ingrandiscono al passaggio del mouse solo se la zona non è compressa e i widget non scorrono. Orologio, data, secondi, formato 24 ore, statistiche e batteria hanno interruttori dedicati. Il pannello segue stile, accento, vetro, grana, bagliore e animazioni correnti.

Le icone di stato di widget, pulsanti dock, pannello Widget e capsula compatta sono generate da `StatusGlyphs` (glifi Segoe Fluent Icons e toni `Default`, `Accent`, `Success`, `Warn`, `Danger`, `Faint`): batteria per livello e carica (AC, in carica, carica, alimentazione collegata non in carica, in scarica, scarica), rete (Wi-Fi, Ethernet, altro, offline), Wi-Fi (connesso, attivo non connesso, spento/non disponibile), Bluetooth (connesso, attivo senza dispositivi, spento/non disponibile), volume/muto e media. Il tooltip del widget riporta lo stato esteso.

## Controlli rapidi

La scheda **Controlli rapidi** agisce sul sistema:

- **Volume e mute:** endpoint COM predefinito (`IAudioEndpointVolume`); lo slider e il pulsante cambiano il volume reale e mostrano la percentuale.
- **Media:** pulsanti precedente, play/pausa e successivo inviano i tasti multimediali di Windows (`keybd_event`), quindi funzionano con il player attivo senza integrarsi nel suo processo.
- **Wi-Fi e Bluetooth:** interruttori delle radio tramite l'API WinRT `Windows.Devices.Radios.Radio`, senza elevazione. Le reti si leggono con `netsh wlan`; da Windows 11 24H2+ il comando richiede il servizio Posizione: se è spento il pannello lo rileva, mostra un avviso con **Apri Posizione** (`ms-settings:privacy-location`) e usa i profili salvati come elenco (senza barre di segnale inventate), così cambio rete e connessione restano possibili. Le reti protette non ancora salvate chiedono la password nel pannello (con **Mostra/Nascondi**, Invio per confermare, Esc per annullare) e creano il profilo dell'utente corrente; il tasto destro su una rete offre Connetti, Disconnetti, Dimentica rete (con conferma) e Impostazioni Wi-Fi. La sezione Bluetooth elenca i dispositivi associati e apre le impostazioni di Windows per associazione e connessione, perché Windows non espone un'API generica di connessione per ogni profilo.
- **Rete:** legge lo stato degli adattatori attivi e mostra interfaccia e velocità; **Apri impostazioni di rete** apre `ms-settings:network-status`.
- **Luminosità:** usa DDC/CI quando il monitor lo espone. Se il display non lo supporta, lo slider viene disabilitato e compare un avviso esplicito; non viene simulato un controllo inesistente.

In **Studio → Controlli** si trovano:

- **Mostra controlli rapidi**: interruttore della superficie e del pulsante in dock.
- **Layout compatto controlli**: larghezza 370 px invece di 410 px, applicata dal vivo.
- I pulsanti **Apri controlli rapidi**.

## Ricerca e barra intelligente

La barra parte dal campo **Cerca o chiedi…** nella dock, dallo Studio o da `Ctrl+Alt+Spazio`, e si apre **in basso sopra la dock** (sotto, se la dock è in alto). È una scheda piena larga fino a 900 DIP (720 di serie) senza margine né cornice scura: la finestra si dimensiona sulla scheda, il campo di ricerca è una sola superficie con bordo netto e sugli schermi bassi il contenuto scorre dopo aver accorciato prima i risultati e poi la scheda intelligente. La dock non prende il fuoco per non rubare i tasti alle finestre: il campo è una porta d'ingresso, il testo si digita nella superficie che si apre. Mostra:

- applicazioni installate nel menu Start, con nome e icona;
- finestre aperte, con titolo, processo e sottotitolo **finestra aperta**;
- azioni della dock, ad esempio aprire widget o controlli;
- una **card intelligente** sopra i risultati per calcoli, comandi e risposte AI. Quando la card è visibile (o non ci sono risultati con una query vuota) il messaggio «Nessun risultato» non compare.

La tastiera è il percorso principale: le frecce scorrono i risultati, `Invio` apre l'app o porta in primo piano la finestra selezionata, `Esc` chiude. Se la card è un comando, `Invio` lo esegue; se è un calcolo o una risposta, `Invio` copia il testo. L'ingranaggio in alto a destra (**Apri Studio dalla ricerca**) apre lo Studio lasciando la ricerca aperta: le modifiche di tema e preset superficie si applicano mentre la ricerca è visibile; chiudendo lo Studio, la ricerca torna in primo piano con il focus sulla casella.

### Cosa capisce in locale

- **Matematica**: `+ − × ÷ ^`, parentesi, decimali con virgola o punto, percentuali come `15% di 240`. Il risultato compare come `= 36` e si copia con `Invio`.
- **Nebula**: dock in alto o in basso, auto-hide on/off, sostituzione o ripristino della taskbar di Windows, barra a tutta larghezza o compatta, icone e altezza della barra (anche con valori), schede on/off, temi per nome (`tema aurora`, `tema scuro`, `tema chiaro`), pannelli e azioni (`apri widget`, `screenshot`, `terminale`, `cestino`, `notifiche`, `blocca`).
- **Windows**: pagine di Impostazioni riconosciute per parola chiave (`impostazioni bluetooth`, `impostazioni schermo`, `impostazioni aggiornamenti`, `ms-settings:...`), volume (`volume al 35`, `alza il volume`, `muto`), luminosità dove il monitor la espone (`luminosità 70`), alimentazione (`spegni`, `riavvia`, `sospendi`, `disconnetti`). Spegnimento, riavvio e disconnessione chiedono sempre conferma. Non vengono inviate scorciatoie per eseguire azioni che l'utente non ha chiesto.
- **App**: `apri <nome>` usa lo stesso catalogo della ricerca e avvia l'app; senza verbo, l'app resta un normale risultato della lista.

L'AI non esegue comandi: risponde e basta. Le azioni le esegue solo il parser locale deterministico.

### Assistente AI (opzionale)

In **Studio → Ricerca → Assistente AI** si configurano endpoint compatibile OpenAI, modello e chiave. L'endpoint predefinito è un punto di partenza modificabile: il client aggiunge `/chat/completions` se manca. La chiave è salvata in `settings.json` nel profilo dell'utente, non viene mostrata nella barra, non finisce nei log né nei report del selftest.

La richiesta parte **solo per una domanda** (punto interrogativo o verbo di domanda) e solo dopo qualche parola, mai per un comando o un calcolo; una nuova digitazione annulla la richiesta precedente. Senza endpoint, modello o chiave la card spiega cosa manca e tutto il resto continua a funzionare. Non c'è alcuna ricerca web: la risposta arriva dal modello scelto.

### Impostazioni

In **Studio → Ricerca**:

- **Abilita ricerca**: interruttore della superficie e della scorciatoia.
- **Cerca finestre aperte**: include o esclude le finestre dai risultati.
- **Larghezza ricerca**: 560–900 px, applicata alla finestra di ricerca.
- **Risposte AI nella barra**, **Endpoint**, **Modello**, **Chiave API**.

La larghezza e l'inclusione delle finestre sono state verificate impostandole, riaprendo la ricerca e dopo il riavvio. La barra intelligente è verificata dal selftest per calcoli, comandi, pagina Windows e client AI (con una risposta HTTP finta): una chiamata reale a un provider richiede la chiave dell'utente e non viene eseguita dai test.

## Misure di questa release

Build 1.1 pubblicata in `dist/`, un monitor 1920×1080, preset superficie **Vetro**, animazioni attive, nessun gruppo di schede aperto. Dock da processo pulito con warm-up iniziale; CPU media del tempo processo su 20 s:

| Scenario | CPU (un core) | Memoria privata |
| --- | --- | --- |
| Dock sola, dopo warm-up 20 s | **1,17%** su 20 s | **98,1 MB** (98,4 MB dopo altri 20 s) |
| Dock + pannello Widget, subito | **0,47%** su 20 s | **128,6 MB** a 2 s; **130,0 MB** dopo 20 s |
| Dopo chiusura del pannello | — | **129,6 MB** a 5 s |
| Watchdog | ~0% | ~6,5 MB |

**La dock sola è sotto il target di 116 MB.** Il pannello aperto non lo è: il pavimento misurato è **128,6–130,0 MB**. La causa è la seconda finestra WPF layered (`AllowsTransparency`) con calendario, grafici e striscia widget; non è heap gestito incontrollato. Alla chiusura il pannello ferma il timer, svuota calendario e striscia, rilascia l'endpoint COM e scende a **129,6 MB**, perché WPF/DWM trattengono cache native di finestra e layout.

Per scendere sotto 116 MB servirebbe unire il pannello alla dock o eliminare la superficie WPF layered; non è stato fatto in questa revisione perché cambierebbe l'architettura richiesta.

## Verifiche eseguite

- Apertura di widget, controlli e ricerca sia dalla dock sia dallo studio.
- Preset Vetro → Minimal → Neon cambiato dal vivo con widget e controlli aperti; la ricerca è stata mantenuta aperta con l'ingranaggio e si è aggiornata dal vivo.
- Animazioni disattivate: apertura di widget e controlli senza fade/slide residui; poi riattivate.
- Misure finali: dock 98,1–98,4 MB / 1,17%; pannello 128,6–130,0 MB / 0,47%; chiusura 129,6 MB. Dock sotto il target di 116 MB, pannello sopra.
- Volume reale portato da 100% a 26% e riportato a 100%; mute reale verificato con un probe COM esterno.
- Media play/pausa verificato osservando il pulsante del Lettore multimediale passare da **Sospendi** a **Riproduci** e viceversa.
- Ricerca della finestra **Senza titolo - Blocco note**: `Invio` l'ha portata in primo piano (titolo della finestra in foreground verificato).
- Ricerca di **Prompt dei comandi**: `Invio` ha avviato un nuovo processo `cmd` (conteggio processi 1 → 2).
- Ricerca con **Cerca finestre aperte** disattivato: la finestra non compare; riattivato: ricompare.
- Larghezza ricerca 800 px e 720 px applicata alla finestra alla riapertura; layout controlli compatto 370 px applicato dal vivo.
- Disattivazione e riattivazione dei pulsanti Widget, Ricerca e Controlli rapidi dalla pagina Studio.
- Animazioni disattivate: apertura e chiusura di widget e controlli senza errori; poi riattivate.
- Persistenza dopo riavvio di `QuickControlsCompact`, `SearchCardWidth` e `SearchIncludeWindows`; i valori di prova sono stati ripristinati ai default.
- Uscita normale con pannello aperto: nessun processo Nebula o watchdog, `taskbar.pending` assente, taskbar nativa visibile.
- `taskkill /F` con pannello aperto: taskbar ripristinata, nessun processo o file pendente.

## Limiti verificati

- **Luminosità:** il monitor di prova non espone DDC/CI; il controllo è disabilitato con avviso. Non è stato possibile verificare una variazione reale di luminosità.
- **Rete:** Nebula legge lo stato e apre le impostazioni di Windows. Attivare o disattivare un adattatore richiede privilegi amministrativi e non viene simulato.
- **Media successivo/precedente:** i tasti vengono inviati realmente, ma la sessione di prova aveva una sola traccia e il pulsante **Avanti** del player era disabilitato. Il cambio traccia non è stato osservato; play/pausa sì.
- **Ricerca:** indicizza il menu Start e le finestre visibili, non l'intero catalogo Store/UWP né file o contenuti delle app.
- **Memoria:** con il pannello aperto il target di 116 MB non è raggiunto; il pavimento è 128,6–130,0 MB, la dock sola 98,1–98,4 MB e dopo la chiusura 129,6 MB. Il costo residuo è WPF layered/native, non heap gestito incontrollato.
- **Monitor/DPI:** è disponibile un solo monitor fisico; multi-monitor e DPI misti non sono stati osservati dal vivo.
