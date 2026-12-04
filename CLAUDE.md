# SoundBoardKing – note per lo sviluppo

## Rilasci e aggiornamento automatico (da rispettare a ogni pubblicazione)

Le app non usano mai l'API REST di GitHub (`api.github.com`) per gli aggiornamenti: senza token permette 60 richieste l'ora per indirizzo IP, in comune fra tutti i dispositivi della stessa rete. Leggono solo link di github.com senza quel limite, e quei link si costruiscono dal **tag** e dai **nomi fissi dei file**: se una release non rispetta le regole qui sotto, le copie installate non la vedono o non riescono a scaricarla. Non reintrodurre l'API (né `GithubSource` di Velopack) per comodità.

Come controllano:
- Windows: Velopack con `SimpleWebSource` su `https://github.com/LoLler111/SoundBoardKing/releases/latest/download/`
  (`UpdateService`), cioè i file dell'ultima release.
- Android: legge `releases/latest/download/releases.win.json` (lo stesso feed) e apre/scarica
  `releases/latest/download/SoundBoardKing-android.apk`.
- Delta: l'ultima release contiene solo il delta dalla versione subito precedente. `UpdateService.WithSafeDeltasAsync`
  lo usa solo se la versione installata è quella precedente (letta dal feed pubblico `releases.atom`,
  `Core/Updates/ReleaseFeed`); altrimenti scarica il pacchetto completo.

Pubblicazione: tag `vX.Y.Z` oppure, dalle sessioni cloud (dove il push dei tag non passa), avvio a mano su main con
`gh api -X POST repos/LoLler111/SoundBoardKing/actions/workflows/release.yml/dispatches -f ref=main`: il workflow
prende la versione da `version.txt` e crea il tag su quel commit.

Regole per ogni release:
1. Tag `vX.Y.Z` uguale a `version.txt` (il workflow lo controlla). Niente altri formati di tag: `releases.atom` e il
   confronto delle versioni leggono `vX.Y.Z`.
2. **Mai pre-release** e mai lasciata in bozza: `releases/latest` considera solo l'ultima release pubblicata non
   pre-release, che deve essere anche segnata come «Latest» (il workflow fa `gh release edit … --draft=false --latest`).
3. Nella release devono esserci, con questi nomi esatti: `releases.win.json`, `SoundBoardKing-X.Y.Z-full.nupkg`
   (e `-delta.nupkg` se c'è), e **`SoundBoardKing-android.apk`**. L'APK va aggiunto *prima* di togliere la bozza (già così nel workflow),
   altrimenti per qualche minuto il telefono trova una release senza APK.
4. Non rinominare né togliere questi file da una release già pubblicata e non cambiare i nomi in `publish.ps1`:
   i nomi sono scritti nel codice (`AppUpdater.APK`, `UpdateService`).
5. Il delta va creato dalla release immediatamente precedente (`publish.ps1 -DownloadPrevious` / `vpk download github`),
   come fa già il workflow.
6. Se cambia il repository o il nome dell'app, vanno aggiornati `UpdateService.RepositoryUrl`, il `updateUrl`
   predefinito in `android/app/build.gradle.kts` e i nomi qui sopra.

Prova prima di pubblicare: Windows `SOUNDBOARDKING_UPDATE_SOURCE=<artifacts\releases>`, Android con
`-PupdateUrl=http://…/` e `artifacts\releases` servita lì (vedi README, «Come si aggiornano»).
