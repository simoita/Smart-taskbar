# Sistema grafico "Materiale"

La grafica di Nebula è ricostruita su un unico linguaggio: superfici piene a
livelli tonali, contorni neutri a filo, un solo accento di stato, nessun alone e
nessun bordo sfumato colorato. Il riferimento è Material 3 (token tonali e ruoli
del colore) tradotto sulle convenzioni del desktop Windows/Fluent (finestra,
barra del titolo, densità, scala DPI).

## 1. Token di colore

Il tema (19 preset, stessi id di sempre) produce una scala tonale; i nomi delle
risorse `C.*` sono quelli usati dalle viste.

| Token | Ruolo | Uso |
| --- | --- | --- |
| `C.Bg` / `C.Panel` | base | fondo finestra |
| `C.SurfaceLow` | contenitore basso | rail di navigazione, campi, piastre neutre |
| `C.SurfaceContainer` | contenitore | anteprime, stati intermedi |
| `C.SurfaceHigh` | contenitore alto | menu, popup, barra schede, card in hover |
| `C.SurfaceHighest` | contenitore massimo | estremi della lastra materiale |
| `C.Card` / `C.CardHover` | card | anteprime e schede |
| `C.Outline` / `C.OutlineVariant` | contorni | bordo esterno 1 px, divisori dei campi |
| `C.Divider` / `C.Separator` | filetti | linee interne da 1 px |
| `C.PrimaryContainer` / `C.OnPrimaryContainer` | accento tonale | app attiva, scheda corrente, data di oggi, piastra logo |
| `C.SecondaryContainer` / `C.OnSecondaryContainer` | accento secondario | scheda attiva (preset Materiale), badge attività |
| `C.Accent` / `C.AccentText` / `C.Accent2` | accento | indicatore attivo, pulsanti primari, grafici |
| `C.DockShell` | lastra barra | riempimento pieno della barra e della dockbar |
| `C.DockSweep` / `C.DockGlint` / `C.DockHighlight` / `C.DockShade` | luce della lastra | gradiente verticale tenue, filo chiaro in alto, ombra in basso |
| `C.DockGrain` | grana | texture procedurale leggera |
| `C.DockGlow` | tinta d'accento | velo tonale opzionale, mai un bagliore |
| `C.DockStroke` | bordo barra | filo neutro da 1 px |
| `C.Track` / `C.Knob` | controlli | binario e pomello di slider e interruttori |

I temi un tempo chiamati "Neon Grid" e "Cyber" si mostrano come **Cobalto** e
**Notturno**; gli id (`neon`, `cyber`) restano invariati, come tutti gli altri.

## 2. Scala delle forme

Tutti i raggi sono numeri interi, calcolati da una misura principale: nessun
bordo o raggio frazionario che si legga come sporco a certe scale DPI.

| Elemento | Raggio |
| --- | --- |
| Scheda Studio | 18 px |
| Scheda dei pannelli (Start, Ricerca, Widget) | 20–24 px secondo il preset superfici |
| Finestra Studio (chrome) | 16 px |
| Anteprima finestra | 16 px esterni, 12 px scheda, 8 px miniatura |
| Controlli, campi, pulsanti | 10–12 px |
| Chip, tasti scorciatoia, tasti icona | 8 px |
| Scheda della tab bar | 8 px (Minimal 6, Materiale 10) |
| Lastra della barra | 16 px a tutta larghezza, 8–30 px flottante |

## 3. Profondità (elevazione)

1. La profondità nasce dal **tono**: base → bassa → contenitore → alta → massima.
2. Ogni superficie ha un **bordo neutro da 1 px** (`C.OutlineVariant`) e, nella
   barra, un filo di luce in alto (`C.DockGlint`/`C.DockHighlight`) e un'ombra
   breve in basso (`C.DockShade`). Sulla taskbar a filo dello schermo il lato
   inferiore scompare.
3. Le ombre sono brevi e scure, senza colore (popup, anteprime, dockbar
   flottante). Non esistono aloni colorati, riflessi diagonali o gradienti
   arcobaleno.
4. L'accento segnala solo **stato o azione**: app attiva, scheda corrente,
   indicatore, pulsante primario, interruttore acceso.

## 4. Barra e dockbar

Misure in DIP. Altezza barra 44–92 (predefinita 62), icona 24/30/36.

| Misura | Formula | Valore predefinito (icona 30) |
| --- | --- | --- |
| Slot icona | clamp(icona + 12, 32, altezza − 6) | 42 |
| Corsia indicatore | fissa | 5 |
| Icona utile | min(icona, slot − corsia − 2) | 30 |
| Raggio slot | 28% dello slot, max 12 | 12 |
| Raggio lastra, tutta larghezza | 16 (18 con finiture semplici) | 16 |
| Raggio lastra, flottante | clamp(8, Angoli × bias tema, altezza/2, 30) | 21 |
| Inset zone | clamp(40% del raggio, 8, 12) | 8 |
| Separatore | 50% dello slot, 18–28 | 21 |
| Pulsante azione (icona dock) | 78% dello slot, 28–34 | 33 |
| Area Start | 40% dello slot, 14–18 | 17 |
| Campo "Cerca o chiedi…" | 4,1 × pulsante azione, 124–148 | 135 |

Indicatori sotto le icone: pillola 16×3, punto 6×6, barra 22×3, tacca 26×2.
L'app attiva riceve una piastra tonale (`C.PrimaryContainer`) dietro icona e
indicatore; l'indicatore attivo si allunga a 18 px e prende l'accento.

Dockbar: compatta **256×44** (raggio 16), espansa **448** di larghezza (raggio
24); stile Pillola usa metà altezza, Minimal 12/18. Dentro la barra eredita lo
slot delle icone (altezza 42, raggio 12) e una larghezza compatta minima di 208.
Gli stili `studio`, `glass`, `flat`, `outline` restano gli id salvati; in
interfaccia sono **Materiale (predefinito)**, **Vetro (trasparente)**,
**Monocolore piatto**, **Monocolore con bordo**. Lo sfondo del desktop traspare
solo con Vetro.

## 5. Tab bar

Barra 34–64 DIP (predefinita 48). Scheda = barra − 10 (38), icona
clamp(barra − 18, 14, 20), chiusura clamp(barra − 16, 16, 18). Sopra la finestra:
raggio 10 in alto (0 da finestra ingrandita), bordo inferiore da 1 px; staccata:
raggio 16. La scheda attiva è una pillola piena (`C.SecondaryContainer`) con barra
di accento 3×14; nel preset Netto la pillola è d'accento con testo `C.OnAccent`.

## 6. Pannelli e finestre

| Superficie | Misura | Raggio |
| --- | --- | --- |
| Start | 790×640 | 24 |
| Ricerca | 720 di larghezza (560–900), altezza automatica | 20–24 dal preset |
| Widget / Controlli / Rete | 440 di larghezza | 20–24 dal preset |
| Studio | 1160×780 max (schermo − 32) | chrome 16, barra titolo 46 |
| Anteprima finestre | 190 × n + 60, scheda 184, miniatura 102 | 16 / 12 / 8 |
| Icone di sistema / Raggruppa | 820×680 / 620×570 | 24 / 22 |

Nei pannelli le sezioni interne sono card a tono più basso (`S.InnerBg`) con
bordo `S.InnerBorder`, raggio `S.InnerRadius` (8–16 secondo il preset) e
padding `S.CardPadding` (16–22). Icona di intestazione e data di oggi usano
`C.PrimaryContainer`/`C.OnPrimaryContainer`.

## 7. Preset superfici

Gli id restano `glass`, `minimal`, `neon`, `soft`, `mono`, `liquid`; in
interfaccia: **Vetro**, **Minimal**, **Netto**, **Soft**, **Mono**, **Materiale**.
Valori di `ThemeEngine.ApplySurfaceResources`:

| Preset | Card / interna | Risultato / controllo | Binario / pomello | Padding card |
| --- | --- | --- | --- | --- |
| Vetro | 20 / 14 | 10 / 10 | 4 / 16 | 20 |
| Minimal | 14 / 10 | 8 / 8 | 3 / 14 | 18 |
| Netto | 16 / 12 | 10 / 10 | 4 / 16 | 18 |
| Soft | 24 / 16 | 12 / 12 | 5 / 18 | 22 |
| Mono | 10 / 8 | 6 / 6 | 3 / 14 | 16 |
| Materiale | 24 / 16 | 12 / 12 | 4 / 18 | 20 |

Materiale è il preset di riferimento: scheda con gradiente tonale verticale
(alto più chiaro), bordo a filo neutro, nessun bagliore. Il selftest
`theme.liquid_surface` verifica che `SurfaceStyle="liquid"` produca raggio 24 e
un `LinearGradientBrush` per `S.CardBg`.

## 8. Tipografia e iconografia

- Testo: `Segoe UI Variable Text`, titoli `SemiBold`, cifre tabulari in orologi
  e contatori. Sezioni in maiuscoletto 10 px con spaziatura ampia.
- Icone di sistema: `Segoe Fluent Icons` a 1,5–2 px di tratto percettivo,
  centrate nella piastra; le icone delle app native restano a colori.
- I glifi della barra non usano più piastre quadrate colorate né gradienti: il
  logo Nebula è la griglia 2×2 di quadratini `C.OnPrimaryContainer` su
  `C.PrimaryContainer`.
- Stili delle icone: Originale, Riquadro, Cerchio, Monocromatico, Profilo (id
  `neon`: piastra `C.PrimaryContainer` con bordo d'accento, senza alone).
