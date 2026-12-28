# Taskbar Windows: sostituzione, AppBar e widget

Nebula non decora la taskbar di Explorer: la **sostituisce** con una barra WPF
propria e registrata nel sistema operativo. Questa pagina spiega cosa viene
fatto davvero, cosa resta nativo e quali sono i limiti.

## Cosa fa Nebula quando sostituisce la taskbar

1. Salva lo stato originale della taskbar in `%APPDATA%\Nebula\taskbar.pending`.
2. Avvia `Nebula.Watchdog.exe` per il ripristino dopo crash o `taskkill /F`.
3. Imposta la taskbar nativa in auto-hide, le dà lo stile **invisibile e non
   cliccabile** (finestra layered con alpha 0 e `WS_EX_TRANSPARENT`) e la
   nasconde. Vale per `Shell_TrayWnd` e per ogni `Shell_SecondaryTrayWnd`,
   quindi anche sui monitor secondari. Su Windows 11 Explorer rimostra la barra
   nativa anche dopo `ShowWindow(SW_HIDE)`: il livello trasparente fa sì che,
   anche quando succede, non si veda e non rubi clic.
4. Installa un hook `EVENT_OBJECT_SHOW`: se Windows mostra di nuovo la barra
   (hover sul bordo o riavvio di Explorer), la rende subito trasparente e la
   nasconde.
5. Crea in un thread dedicato un host `Shell_TrayWnd` nascosto, sopra quello di
   Explorer, con la figlia `TrayNotifyWnd`: è la finestra che le applicazioni
   trovano quando chiamano `Shell_NotifyIcon`. Ogni notifica viene letta per
   l'area di notifica di Nebula e inoltrata invariata a Explorer; vengono
   inoltrati anche i messaggi AppBar e `Shell_NotifyIconGetRect`. All'avvio
   dell'host viene inviato il broadcast `TaskbarCreated` perché le app
   registrino di nuovo le proprie icone.
6. Registra la barra Nebula con l'API **AppBar** (`SHAppBarMessage` con
   `ABM_NEW`, `ABM_QUERYPOS` e `ABM_SETPOS`). La striscia riservata viene
   rimossa dall'area di lavoro di Windows, quindi le finestre massimizzate si
   fermano esattamente al bordo della barra. Dopo `ABM_SETPOS` Nebula legge
   `SPI_GETWORKAREA` e considera riuscita la registrazione solo se l'area di
   lavoro è davvero cambiata; altrimenti forza `ABM_REMOVE` + `ABM_NEW`.
7. Mantiene un guard timer da 1 secondo: a ogni tick controlla che la barra
   primaria sia ancora nascosta e trasparente, e ogni quattro tick controlla
   tutte le barre, riasserisce l'auto-hide e verifica che nessuna sia
   ricomparsa. Se Explorer azzera lo stile, la guardia lo rimette.

L'AppBar è lo stesso meccanismo che usa la taskbar di sistema. Non è un trucco
grafico: è Windows che riserva lo spazio e ridimensiona le finestre.

Se il preflight non trova `Shell_TrayWnd`, il watchdog accanto all'eseguibile
o una directory di stato scrivibile, Nebula **non nasconde** la taskbar. Se
l'AppBar non riserva davvero l'area di lavoro, la dock viene nascosta e la
taskbar nativa viene ripristinata.

## Verifica automatica (selftest)

```powershell
.\dist\Nebula.exe --selftest
```

Il selftest usa una directory impostazioni temporanea, non modifica il profilo
utente e ripristina la taskbar in `finally`. Usa lo stesso mutex dell'avvio
normale: se Nebula è già attiva, il nuovo processo cede con codice 0 senza
toccare taskbar, AppBar o watchdog. Da un avvio pulito produce un report e
screenshot in `artifacts/selftest/<timestamp>/` e controlla, con valori reali:

- `Shell_TrayWnd`/`Shell_SecondaryTrayWnd` nascoste, trasparenti e non cliccabili, anche dopo che il test simula Explorer che rimostra la barra;
- `ABM_NEW`/`ABM_SETPOS` e area di lavoro riservata (misurata con
  `SystemParametersInfo`);
- barra a tutta larghezza e margine laterale esatto;
- una finestra WinForms massimizzata ferma il **client** esattamente sopra la
  barra;
- l'host `Shell_TrayWnd` di Nebula, distinto da quello di Explorer, e un'icona reale registrata con `Shell_NotifyIcon` che arriva all'host, compare nella barra, riceve il clic e sparisce dopo `NIM_DELETE`;
- i widget nell'ordine salvato, poi riordino, salvataggio e rilettura;
- dieci pagine Studio a 1280×720 e 1920×1080, con controllo di clipping,
  sovrapposizioni e raggiungibilità del fondo;
- chiusura con taskbar nativa visibile e work area ripristinata.

Il watchdog del selftest ha anche un timeout massimo: se l'harness si blocca,
termina il processo e ripristina la shell. `scripts/ripristina-taskbar.cmd`
resta la via manuale garantita.

## Layout a tutta larghezza

Con **Dock → Integrazione con Windows → Barra a tutta larghezza** attivo, la
barra occupa la larghezza del monitor selezionato e distribuisce le tre zone:

```text
[ app e avvio ]                 [ widget ]                 [ azioni ]
```

L'ordine delle zone resta configurabile da **Zone della dock**. Se una zona
viene nascosta, le altre si ricompongono senza lasciare buchi. Senza la barra a
tutta larghezza la dock torna una pillola centrata, ma può comunque riservare lo
spazio con l'AppBar.

## Widget nella taskbar

**Studio → Widget → Widget nella taskbar** permette di aggiungere, rimuovere e
riordinare i widget che vivono direttamente nella barra:

| Widget | Cosa mostra o apre |
| --- | --- |
| Orologio | Ora e data, secondi e formato 24h opzionali |
| Data | Giorno e data completi; clic per il calendario |
| CPU / RAM / CPU + RAM | Percentuale e barra in tempo reale |
| Dettaglio RAM | Memoria usata sul totale, in GB |
| Disco | Spazio libero e utilizzo del volume di sistema |
| Uptime | Tempo dall'accensione del PC |
| Batteria | Percentuale o alimentazione AC |
| Rete | Nome dell'adattatore attivo o `Offline` |
| Volume | Volume di Windows; clic per muto/riattiva |
| Luminosità | Luminosità del monitor principale, se controllabile |
| Media | Play/pausa del player attivo, con titolo e artista |
| Ricerca | Apre la ricerca globale |
| Schede | Apre il selettore dei gruppi di finestre |
| Pannello widget | Apre calendario, sistema e widget |
| Controlli rapidi | Apre volume, media e rete |
| Impostazioni | Apre Nebula Studio |
| Notifiche | Apre il centro notifiche (`Win+N`) |
| Impostazioni rapide | Apre rete, volume e luminosità (`Win+A`) |
| Panoramica | Mostra tutte le finestre (`Win+Tab`) |
| Mostra desktop | Riduce a icona tutte le finestre (`Win+D`) |
| Cattura schermo | Avvia lo strumento di cattura (`Win+Shift+S`) |
| Appunti | Apre la cronologia appunti (`Win+V`) |
| Emoji | Apre la tastiera emoji (`Win+.`) |
| Blocca | Blocca la sessione (`Win+L`) |
| Wi-Fi / Bluetooth | Aprono il pannello **Rete** di Nebula, con radio, reti e dispositivi |
| Esplora file | Apre la cartella personale |
| Terminale | Apre Windows Terminal o PowerShell |
| Gestione attività | Apre Gestione attività |
| Cestino | Apre il cestino |
| Separatore | Linea verticale tra due gruppi |

Il catalogo contiene 33 widget e la barra ne accetta fino a 40. Quando i widget
non entrano nella larghezza disponibile, la barra non li taglia: la zona sistema
ha uno scroller orizzontale e la **rotellina del mouse** la fa scorrere. Ogni
widget aggiorna i propri valori dentro un `try/catch`: un sensore assente
(batteria, luminosità, endpoint audio) mostra `—` solo nel proprio riquadro e
non interrompe gli altri né il timer della barra.

Ogni widget può restare **Espanso** (icona, valore e barra) oppure essere
ridotto a **Icona**, dal pulsante nella sua riga in **Studio → Widget**. La
scelta è salvata per singolo widget in `TaskbarWidgetModes` (`icon`; l'assenza
della chiave significa espanso). I widget espansi si ingrandiscono del 16% al
passaggio del mouse, senza spostare gli altri; quelli in modalità icona restano
compatti.

La lista è salvata in `settings.json` come `TaskbarWidgets`. I vecchi
interruttori `ShowClock`, `ShowStats` e `ShowBattery` vengono usati una sola
volta per migrare la configurazione esistente, poi la lista è l'unica fonte di
verità. I widget sono indipendenti dall'ordine delle zone e possono stare anche
in una dock non a tutta larghezza.

## Superficie della barra

La barra usa di default la finitura **Studio**: una lastra satinata quasi opaca con gradiente verticale del tema, filo di luce superiore, grana procedurale molto fine, lavaggio diagonale e due aloni d'accento. Barra, Dockbar e schede condividono lo stesso materiale, così le superfici non sembrano pezzi diversi. In **Studio → Stile → Finitura della barra** restano disponibili:

- **Studio** (predefinita): superficie satinata con luce, grana e accento del tema;
- **Vetro**: superficie più trasparente con bagliori e riflesso liquido;
- **Monocolore piatto**: un solo colore pieno del tema, senza bordo, linee d'accento, bagliori o grana;
- **Contorno**: come Vetro, ma con il bordo del tema più marcato.

I profili creati prima della 1.15.0 passano una volta a **Studio** durante l'aggiornamento (schema impostazioni 4); la scelta si può cambiare in qualsiasi momento. La grana è generata in memoria a 128×128 px, quindi non aggiunge file né immagini al pacchetto.

## Ingresso animato della dock

La dock entra in scena come un unico blocco: parte oltre il bordo dello schermo
e sale al suo posto in circa 380 ms (divisi per **Velocità** in **Studio →
Animazioni**), mentre l'opacità la accompagna. Prima il contenuto faceva una
seconda animazione dentro una finestra già ferma, e le icone che arrivavano
dopo comparivano di colpo: ora ogni icona nuova (un'app appena aperta, un pin
aggiunto) entra con una dissolvenza breve, senza spostare le altre.

Con **Animazioni fluide** disattivato la barra compare e scompare senza
transizioni. L'auto-hide alla ricomparsa usa la stessa salita con un'easing più
morbido; in chiusura la barra scende oltre il bordo.

## Pulsanti della dockbar

**Studio → Dock → Pulsanti della dockbar** aggiunge alla zona azioni qualunque
voce del catalogo, oltre ai pulsanti fissi (Schede, Cerca, Widget, Controlli,
Impostazioni). Ogni voce è un pulsante che apre un pannello Nebula, esegue una
funzione di Windows o comanda un widget; l'ordine è quello della lista e si
cambia con le frecce.

La lista è salvata in `settings.json` come `DockButtons`. Alla prima apertura
contiene Mostra desktop, Panoramica, Cattura schermo, Appunti, Blocca e Cestino.
Il caricamento scarta le voci sconosciute e i doppioni e si ferma a 12 pulsanti,
così la zona azioni resta leggibile anche con un file di impostazioni modificato
a mano. I pulsanti usano lo stesso esecutore dei widget della barra
(`RunQuickAction`): una sola implementazione per ogni funzione.

## Come fanno le app che sostituiscono la taskbar

Esistono due famiglie di soluzioni.

| Approccio | Esempi | Come funziona | Rischio |
| --- | --- | --- | --- |
| Patch di Explorer | StartAllBack, ExplorerPatcher, mod di Windhawk | Iniettano codice o stili XAML in `explorer.exe` e ridisegnano `Shell_TrayWnd` dall'interno | Si rompe a ogni aggiornamento di Windows, richiede injection e può interferire con Start, ricerca e sicurezza |
| Barra separata + shell nascosta | RetroBar, dock e barre AppBar come Nebula | Un processo proprio crea la barra, nasconde `Shell_TrayWnd` e le `Shell_SecondaryTrayWnd` e riserva il bordo con l'API AppBar | Va gestito il riavvio di Explorer, la visibilità della barra nativa e il ripristino dopo un crash |

Nebula usa la seconda famiglia: nessuna iniezione, nessun file di sistema modificato, sessione elevata dalla 1.15.0. RetroBar, la sostituzione open source più diffusa, fa lo stesso e nelle sue note dichiara che gli aggiornamenti recenti di Windows 11 possono rendere più difficile nascondere la barra nativa: è la conferma che il punto critico non è disegnare la barra, ma **restare proprietari del bordo** mentre la shell cambia sotto. Per questo Nebula non si affida al solo `ShowWindow(SW_HIDE)`: la barra nativa viene anche resa trasparente e non cliccabile, una tecnica usata anche da altri sostituti open source per Windows 11.

### Cosa rende affidabile la sostituzione

1. **AppBar completa, non solo una finestra sopra la barra.** `ABM_NEW`, `ABM_QUERYPOS` e `ABM_SETPOS` riservano la striscia; la verifica legge `rcWork` con `GetMonitorInfo`, perché `ABM_SETPOS` può rispondere "ok" senza aver davvero cambiato l'area di lavoro.
2. **Protocollo di notifica.** Microsoft chiede di rispondere ad `ABN_POSCHANGED` con una nuova coppia `ABM_QUERYPOS`/`ABM_SETPOS` e di inviare `ABM_ACTIVATE` su `WM_ACTIVATE` e `ABM_WINDOWPOSCHANGED` su `WM_WINDOWPOSCHANGED`. Senza queste risposte un'altra AppBar sullo stesso bordo può far perdere la prenotazione.
3. **Riavvio di Explorer.** `Shell_TrayWnd` viene distrutta e ricreata: la registrazione AppBar muore con la vecchia shell e la barra nativa ricompare. Nebula ascolta il messaggio broadcast `TaskbarCreated` e, indipendentemente da quello, confronta l'HWND a ogni tick del guard: sulla nuova barra rimette `ABS_AUTOHIDE`, la rende trasparente e la nasconde, e lascia che la dock riregistri l'AppBar.
4. **Auto-hide della barra nativa.** `ABM_SETSTATE` con `ABS_AUTOHIDE` toglie alla barra nativa la striscia riservata, così non compete con quella di Nebula. Lo stato viene riasserito nella scansione completa ogni quattro secondi, perché Explorer può ripristinarlo.
5. **Doppio strato invisibile.** `WS_EX_LAYERED` con alpha 0 e `WS_EX_TRANSPARENT` rende la barra nativa invisibile e non cliccabile anche se Explorer riesce a rimostrarla. Nebula verifica la presenza dello stile (non solo `IsWindowVisible`) e lo riapplica se Explorer lo azzera.
6. **Hook + timer.** `EVENT_OBJECT_SHOW` rende subito trasparente e nasconde la barra nativa quando la shell la mostra (hover sul bordo, riavvio di Explorer); un guard da un secondo e una scansione completa ogni quattro secondi coprono i casi in cui l'evento non arrivi e i monitor secondari.
7. **Watchdog e stato pendente.** `Nebula.Watchdog.exe` ripristina la barra nativa se il processo muore; `taskbar.pending` dice al watchdog quale sessione possiede la barra. Il watchdog toglie prima lo stile trasparente, poi mostra la barra, su tutti i monitor. Il preflight impedisce di nasconderla se il watchdog o lo stato non sono disponibili.
8. **Un solo proprietario.** Un mutex impedisce a due istanze di contendersi AppBar, bordo e watchdog; due barre sullo stesso bordo si sposterebbero a vicenda.

### Cosa non si può garantire

- Durante il riavvio di Explorer la nuova barra nativa può esistere per qualche istante prima che l'hook o la guardia la rendano trasparente: la finestra la crea la shell, non Nebula. Lo strato trasparente resta attivo finché Nebula è in esecuzione, quindi anche in quel caso non diventa visibile o cliccabile.
- Start, ricerca, centro notifiche e flyout restano di Windows; Nebula li apre tramite scorciatoie o superfici proprie.
- Se un altro programma registra un'AppBar sullo stesso bordo, Windows può spostare o ridurre la striscia; Nebula segue il rettangolo concesso e riprova.
- Le patch di Explorer possono convivere male con una barra separata: meglio usare una sola soluzione per volta.

## Perché Nebula chiede i privilegi di amministratore

Tecnicamente nascondere `Shell_TrayWnd`, metterla in auto-hide e registrare
l'AppBar funziona anche da un processo normale: la barra appartiene alla stessa
sessione utente. Le uniche vie che richiedono davvero l'amministratore per
sostituire la shell sono `Winlogon\Shell` e la modalità chiosco, che però
rimuovono Explorer e non sono adatte all'uso quotidiano.

Dalla 1.15.0 Nebula usa comunque una sessione elevata per l'avvio normale, per
un motivo pratico: in una sessione mista il controllo dell'interfaccia (UIPI)
impedisce a una finestra non elevata di interagire con finestre e processi
elevati, e Windows può ripristinare la barra nativa o spostare l'AppBar in
situazioni in cui un processo normale non può correggere la posizione. Con
l'elevazione:

- la barra e l'AppBar restano sotto il controllo di Nebula anche quando la
  shell viene riavviata o un'applicazione elevata passa in primo piano;
- l'avvio automatico può usare un'attività pianificata con privilegi massimi e
  non chiede UAC a ogni accesso;
- la posizione della barra può essere verificata e corretta senza blocchi di
  permessi.

L'elevazione non cambia le regole di sicurezza della shell: Nebula continua a
non iniettare codice in Explorer e a non modificare file di sistema. I comandi
di servizio `--restore-taskbar`, `--restore-icons`, `--exit` e `--selftest`
restano **non elevati**, così l'installer, il watchdog e il ripristino
d'emergenza funzionano anche se Nebula è bloccata. Per disattivare il rilancio
UAC (solo diagnostica) si imposta `NEBULA_NO_ELEVATE=1`.

## Se la barra non è al suo posto

L'avvio ora parte da una posizione manuale sul bordo del monitor selezionato,
non dalla posizione predefinita di Windows. L'ingresso animato ha un timer di
chiusura forzata: se l'animazione non arriva alla fine, la barra viene comunque
mostrata al 100% di opacità e ancorata al bordo. Una guardia a 350 ms dopo il
primo layout e a ogni tick del timer di controllo confronta la posizione reale
con quella attesa e corregge top e left; lo stesso vale dopo un cambio di
monitor o di DPI. Se un errore durante il caricamento impedisce il layout
normale, la barra compare in modalità di ripiego sul bordo e scrive l'errore in
`app.log`. La riga `Dock ready` in `app.log` riporta posizione, dimensione ed
esito dell'AppBar per ogni avvio.

## Area di notifica nativa

Quando la sostituzione è attiva, la barra di Nebula non si limita a nascondere
quella di Windows: ne prende il posto anche come **area di notifica**. Apps e
servizi chiamano `Shell_NotifyIcon`; Windows consegna quei dati alla prima
finestra di classe `Shell_TrayWnd` in ordine Z. Nebula ne crea una propria,
nascosta, `WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE`, con una
finestra figlia `TrayNotifyWnd`, in un thread con message loop separato. La
barra di Explorer resta al suo posto, nascosta e trasparente, e riceve una
copia di ogni messaggio: così le icone non si perdono e, quando Nebula si
ferma o termina, Explorer è già completo.

- **Lettura del payload**: Nebula legge `WM_COPYDATA` con `dwData = 1` (firma
  `0x34753423`, operazione `NIM_ADD`/`MODIFY`/`DELETE`/`SETFOCUS`/`SETVERSION`,
  `NOTIFYICONDATAW` con handle a 32 bit), estrae icona, tooltip, stato e
  callback. Le stesse regole sono usate dai progetti sostituti moderni come
  ManagedShell/RetroBar e GroveShell.
- **Cosa mostra**: le icone con immagine e non nascoste (`NIS_HIDDEN`). Le
  preferenze di promozione vengono lette da
  `HKCU\Control Panel\NotifyIconSettings` (fino a 8 icone nella barra); le
  altre restano raggiungibili dal **chevron**. Se la chiave non esiste, le
  icone con immagine stanno tutte nella barra.
- **Clic**: il clic sinistro invia basso, alto e `NIN_SELECT` (più
  `WM_CONTEXTMENU` con il tasto destro); il doppio clic invia
  `WM_LBUTTONDOWN`, `WM_LBUTTONDBLCLK` e `WM_LBUTTONUP`. Con
  `NOTIFYICON_VERSION_4` il punto del cursore viaggia in `wParam` e l'evento
  più l'id dell'icona in `lParam`, come sulla taskbar vera.
- **Compatibilità**: essendo Nebula elevata, l'host chiama
  `ChangeWindowMessageFilterEx(WM_COPYDATA, MSGFLT_ALLOW)` per ricevere i
  messaggi delle applicazioni non elevate. La proprietà `TaskbandHWND` viene
  copiata da Explorer per `ITaskbarList`. Se Explorer si riavvia, l'host
  riprende il primo posto in ordine Z al tick successivo e continua a
  inoltrare i messaggi alla nuova barra.

Limiti dichiarati: la barra di Explorer resta nel processo Explorer (non viene
rimossa con iniezione né con una shell sostitutiva in Winlogon), quindi serve
comunque il ghosting descritto sopra; rete, volume e batteria di Explorer non
sono icone `Shell_NotifyIcon` e restano i widget di Nebula. I menu e i flyout
nativi delle app (volume di sistema, rete, calendario) continuano ad aprirsi
da Windows quando l'app li richiede tramite la propria icona.

## Confronto con Windows 11 Taskbar Styler (Windhawk)

[Windows 11 Taskbar Styler](https://windhawk.net/mods/windows-11-taskbar-styler)
è un mod di Windhawk che **inietta stili XAML dentro Explorer**: cambia colori,
raggi, spaziature e visibilità degli elementi della taskbar nativa. È potente,
ma richiede Windhawk, iniezione nel processo di Explorer e può rompersi a ogni
aggiornamento di Windows.

Nebula segue un approccio diverso:

| Aspetto | Taskbar Styler (Windhawk) | Nebula |
| --- | --- | --- |
| Dove gira la UI | Dentro `explorer.exe` | Processo WPF separato |
| Personalizzazione | Stili XAML sugli elementi nativi | Barra e widget propri, riordinabili |
| Spazio riservato | Taskbar nativa | AppBar registrata da Nebula |
| Start, calendario e flyout | Nativi, stylabili in parte | Restano nativi di Windows |
| Rischio dopo un update | Alto (dipende da Explorer) | Basso (nessuna iniezione) |
| Ripristino dopo crash | Explorer riavvia la barra originale | Watchdog + stato pendente |

L'ispirazione presa da Taskbar Styler è il modello visivo: barra a tutta
larghezza, gruppo centrale, aree sinistra/centro/destra, icone compatte,
trasparenza e hover curati. Nebula non inietta nulla in Explorer e non modifica
i file di sistema: possiede una finestra AppBar separata.

## Cosa resta nativo

- Il menu Start, il centro notifiche, il calendario di Windows e i flyout di
  volume/rete restano quelli di Windows. Aprirli dalla barra Nebula usa le
  scorciatoie o le superfici Nebula equivalenti, non li ridisegna.
- Le **icone dell'area di notifica** delle app vengono ricevute e mostrate da
  Nebula (barra e chevron), ma i widget di sistema rete/volume/batteria di
  Explorer non sono icone tray e restano widget Nebula.
- Le finestre UWP protette o elevate non possono essere raggruppate nelle
  schede; è un limite di `SetParent`/DWM, non della barra.
- La barra non diventa la taskbar predefinita di Windows: è attiva solo mentre
  Nebula è in esecuzione. All'uscita viene ripristinata quella originale.

## Stabilità con molte app aperte

Con molti programmi aperti la barra non deve ridisegnarsi o spostarsi a ogni evento:

- **Elenco app incrementale.** `DockViewModel.RefreshItems` riusa i `DockItemViewModel` già esistenti e inserisce, sposta o rimuove solo le voci cambiate; `DockItemViewModel.UpdateGroup` avvisa solo le proprietà realmente diverse (attivo, ridotto, titolo, icona). Prima ogni nuova app svuotava l'elenco e ricreava tutte le icone, facendo lampeggiare la zona app.
- **Area di notifica stabile.** I tooltip aggiornati dalle app vengono scritti in place su `TrayIconViewModel` senza ricostruire le collezioni; aggiunte, rimozioni e cambi di icona sono accorpati in 120 ms. `DockWindow` ricostruisce le zone solo quando l'area di notifica passa da vuota a piena (o viceversa), non per ogni icona; un aggiornamento dell'area di notifica non chiama più `ABM_SETPOS`.
- **AppBar solo quando serve.** `TaskbarAppBar.Apply` chiama `ABM_QUERYPOS`/`ABM_SETPOS` solo se cambiano bordo, altezza o monitor, dopo `ABN_POSCHANGED`, un errore di riapplicazione, `TaskbarCreated` o una nuova registrazione. Un riposizionamento interno non muove più l'area di lavoro né fa lampeggiare la barra. La larghezza a tutta larghezza resta centrata sul margine anche con il bordo non client della finestra.
- **Schermo intero riconosciuto davvero.** `WindowTracker.LooksLikeFullscreenWindow` esclude le finestre massimizzate normali (`WS_MAXIMIZE` con barra del titolo) e le finestre strumento: una finestra massimizzata non fa più entrare la barra in auto-hide. Il fullscreen deve essere letto in due controlli consecutivi e, dopo una ricomparsa automatica, la barra resta visibile almeno 650 ms prima di potersi richiudere.

Il selftest copre questi casi con `dock.items_reused`, `fullscreen.maximized_excluded`, `appbar.no_redundant_setpos`, `tray.updates_stable` e `tray.native.removed`.

## Se la barra non riserva lo spazio

Dopo l'avvio Nebula attende fino a 5 secondi che la finestra sia disposta e
l'AppBar registrata. Se non lo è, ripristina la taskbar nativa e **riprova ogni
15 secondi per 8 volte**; la stessa ripresa avviene se il watchdog non riesce a
restare attivo. La scelta salvata non viene spenta: un errore transitorio non
disattiva più la sostituzione per gli avvii successivi.

1. Controlla che **Sostituisci la taskbar di Windows** e **Riserva lo spazio
   come una taskbar** siano attivi.
2. Disattiva e riattiva **Riserva lo spazio** per forzare una nuova
   registrazione AppBar.
3. Verifica `%APPDATA%\Nebula\app.log` per le righe `AppBar reserved`,
   `AppBar released`, `AppBar reservation was not applied`,
   `Taskbar replacement verified after startup` e
   `Taskbar replacement retry N/8`.
4. Se un altro programma usa l'AppBar sullo stesso bordo, Windows può spostare
   la striscia: chiudi l'altro programma o cambia bordo alla dock.
5. Se il preflight fallisce, Nebula lascia la taskbar nativa visibile e non
   mostra la dock: controlla `Nebula.Watchdog.exe` e `app.log`.

## Ripristino

Uscita normale, crash e terminazione forzata sono gestiti da
[docs/ripristino-taskbar.md](ripristino-taskbar.md). L'AppBar è legata alla
finestra di Nebula: quando il processo termina, Windows rimuove la prenotazione
e l'area di lavoro torna disponibile. Il watchdog ripristina la taskbar nativa
visibile (senza auto-hide).

## Riavvio di Explorer

Se Explorer si riavvia mentre Nebula è attiva, la vecchia registrazione AppBar
muore con la shell. Oltre al messaggio `TaskbarCreated`, il guard confronta a
ogni tick l'HWND di `Shell_TrayWnd`: se cambia, rimette `ABS_AUTOHIDE`, nasconde
la nuova barra e lascia che la dock riregistri l'AppBar. Il selftest ha riprodotto un riavvio reale di Explorer: la
work area è passata da 1008 a 1032 e la barra nativa è ricomparsa. Nebula ha
rilevato che `ABM_SETPOS` non aveva riservato l'area, ha forzato
`ABM_REMOVE`/`ABM_NEW`, ha richiuso la nuova barra nativa e la work area è
tornata a 1008. Alla chiusura dell'app la taskbar nativa è tornata visibile.
