# PhotoSiMessaging

Libreria ASP.NET (net10.0) per parlare col **sidecarmq** PhotoSi. Due mattoni indipendenti:

- **`MapMessaging`** — superficie in ingresso: dichiari RPC, subscriber pub/sub e job con una riga
  l'uno, con il nome che hanno in `deployment.yml`. Route e contratto `/_init` (letto dal sidecar)
  derivano dalla stessa chiamata, quindi non possono divergere. Serviti su una porta dedicata,
  esclusi da OpenAPI.
- **`IMessagingClient`** — uscita: pubblichi eventi e fai RPC verso altri servizi passando dal
  bridge HTTP del sidecar (`SIDECAR_URI`, default `http://localhost:8005`).

## Install

```
dotnet add package PhotoSiMessaging
```

## Convenzione dei contratti

Directory e nome del messaggio sono **dedotti dal tipo**, come in sls-messaging: il terzo
segmento del namespace è la directory, il nome del tipo è il nome del messaggio.

```csharp
namespace CartService.Directory.CartServiceDirectory.Request  { public record TestRpc(string? Text); }
namespace CartService.Directory.CartServiceDirectory.Response { public record TestRpc(string Echo, DateTimeOffset ReceivedAt); }
namespace CartService.Directory.CartServiceDirectory.Message  { public record TestPubSub(string? Text); }
//                              ^^^^^^^^^^^^^^^^^^^^ directory        ^^^^^^^ name
```

## Client (uscita)

```csharp
builder.Services.AddMessagingClient(); // legge SIDECAR_URI (default http://localhost:8005)
```

```csharp
public class MyService(IMessagingClient messaging)
{
    public async Task DoWork()
    {
        // RPC: PhotosiMessage.CartServiceDirectory:Request.TestRpc
        var reply = await messaging.CallAsync<Request.TestRpc, Response.TestRpc>(new Request.TestRpc("hi"));

        // pub/sub: PhotosiMessage.CartServiceDirectory:Message.TestPubSub
        await messaging.PublishAsync(new Message.TestPubSub("hi"));           // guaranteed
        await messaging.PublishAsync(new Message.TestPubSub("hi"), guaranteed: false); // best effort

        // pub/sub con suffix: PhotosiMessage.CartServiceDirectory:Message.TestPubSub.Card
        await messaging.PublishAsync(new Message.TestPubSub("hi"), "Card");

        // directory + nome espliciti (+ suffix opzionale), come CallAsync(directory, name, ...)
        await messaging.PublishAsync("FileMoverDirectory", "DeleteFiles", files);
    }
}
```

`IMessagingClient` è un'interfaccia: nei test dei tuoi handler la mocki senza toccare HttpClient.

I body (RPC e pub/sub) viaggiano camelCase con gli **enum come stringhe**, come SlsMessaging e il FaaS:
in lettura sono accettati anche gli enum numerici.

Ogni chiamata ha una scadenza: `timeoutMs` + 2 s per le RPC (a `timeoutMs` il sidecar risponde già 550
TIMEOUT da solo) e 10 s per le publish. Se scade, cioè il sidecar è bloccato o saturo, arriva una
`TimeoutException` (codice TIMEOUT) invece di restare appesi. Gli overload con `CancellationToken`
(es. `CallAsync<TReq, TRes>(request, cancellationToken)`) annullano la chiamata quando il chiamante rinuncia
(richiesta interrotta, shutdown): in quel caso arriva un'`OperationCanceledException`, non un TIMEOUT.

### Errori tipizzati

Un servizio remoto che fallisce risponde `550 {ExceptionCode, ExceptionMessage, ExceptionDetail}`:
`CallAsync`/`PublishAsync` lo ricostruiscono nella `BaseException` corrispondente
(`ObjectNotFoundException`, `ValidationException`, `TimeoutException`, ... in
`PhotoSiMessaging.Exceptions`). Un 429 del broker diventa `TooManyRequestsException`; ogni altro
status `SomethingWentWrongException`. Su un errore RPC l'eccezione porta in `Data`:
`Request Type` (`directory:name`), `Request Message` (il body inviato, camelCase come sul filo)
e, per errori non-550, `Response Body`.

### Retry

Solo per le RPC e solo su fallimenti di **trasporto** (`HttpRequestException`): 3 tentativi
esponenziali (0/200/400 ms). Un 550 o 429 non viene mai ritentato; il pub/sub non viene mai
ritentato (ritentare = rischiare un duplicato).

## Subscriber (ingresso)

```csharp
app.MapMessaging(messaging =>
{
    messaging.AddRpc("get-timestamp", GetTimestamp.Handle);     // rpc.endpoints in deployment.yml
    messaging.AddPubSub("log-timestamp", LogTimestamp.Handle);  // pubsub.endpoints in deployment.yml
    messaging.AddJob("cleanup", Cleanup.Handle);                // jobs in deployment.yml
});
```

Il codice dichiara solo il nome. Topic, code, prefetch, DMQ e schedule stanno in `deployment.yml`,
alla radice del repository.

Un'istruzione per endpoint: come `MapPost`, `AddRpc` e `AddPubSub` restituiscono l'endpoint appena
aggiunto, non il builder, quindi dopo si configura solo quello:

```csharp
messaging.AddRpc("get-order", GetOrder.Handle).AddValidator<OrderValidator>();
```

- `AddValidator<T>()` valida il messaggio con FluentValidation prima dell'handler. Se non è valido
  risponde `550 INVALID_MESSAGE`. Il validator va registrato in DI.
  - Se l'handler non ha un parametro del tipo validato il servizio non parte: il validator non
    girerebbe mai e i messaggi passerebbero senza controllo.
- `AddEndpointFilter` e le altre estensioni ASP.NET su `IEndpointConventionBuilder` valgono solo per
  quell'endpoint. Un'eccezione lanciata da un filtro è gestita come quelle dell'handler (550/500).
- `AddJob` non restituisce nulla.

- Nomi, gli stessi del file, in kebab-case come nella RFC (RPC, PubSub e job):
  - lettere minuscole, cifre e `-`, prima una lettera;
  - univoci per tipo. Un RPC, un PubSub e un job possono avere lo stesso nome.
- Rotte: `POST /rpc/<nome>` e `POST /pubsub/<nome>`. **È un contratto**: il sidecar le ricava dal
  nome in `messaging.yaml`.
- Un PubSub può avere più topic sulla stessa coda. L'handler legge quello di provenienza da
  `[FromHeader(Name = "X-Photosi-Topic")]`.
- `GET /_init` elenca i nomi degli endpoint, divisi per tipo, ognuno dei due elenchi in ordine
  alfabetico:

  ```json
  { "rpc": ["get-timestamp"], "pubsub": ["cleanup", "log-timestamp"] }
  ```

  Il sidecar lo legge una volta all'avvio, per controllare che il servizio esponga gli endpoint del
  suo gruppo in `messaging.yaml`, ognuno nell'elenco del suo tipo. Solo i nomi: la rotta la ricava
  dal nome, topic e code stanno nel file. I job non ci sono, perché il servizio non li espone; i
  gruppi neanche, perché il servizio non li conosce.
  - `rpc` e `pubsub` ci sono sempre, vuoti se il servizio non ha endpoint di quel tipo (solo RPC o
    solo PubSub). Se l'elenco vuoto è giusto lo dice `messaging.yaml`.
  - I nomi `rpc` e `pubsub` non dipendono dalle opzioni JSON del servizio.
  - Il sidecar ignora le chiavi che non conosce: una chiave aggiunta in futuro non rompe i sidecar
    già in esercizio.

> **Serve un sidecar che legge `messaging.yaml`.** Quelli fino alla 1.0.1 ricavano topic e code da
> `/_init`, che non li contiene più: il servizio diventerebbe ready senza ricevere i suoi messaggi.
> I servizi non ancora migrati restano sulla 0.17.0, l'ultima con `MapRpc`, `MapPubSub` e `MapJob`.

Ogni handler è un normale delegate minimal-API. Per l'RPC **il body della risposta HTTP è la
reply** (serializzato camelCase, il default ASP.NET). Un handler — rpc **o pub/sub** — che
lancia una `BaseException` risponde automaticamente `550 + {ExceptionCode, ...}` (PascalCase,
il casing che tutti i client dell'ecosistema decodificano) e viene loggato secondo il suo
`Level`, come faceva la runtime FaaS. Sull'RPC il chiamante riceve l'eccezione **tipizzata**,
non un generico `SOMETHING_WENT_WRONG`; sul pub/sub il 550 dice al sidecar che è un esito di
business: non conteggiato tra le function failure e mai parcheggiato nella DMQ.
Un'eccezione **non**-PMS risponde invece `500` con `<Tipo>: <messaggio>` nel body (sempre come
la runtime FaaS): il sidecar lo copia nell'`errorDescription` della busta bad-message/DMQ — un
500 ASP.NET nudo avrebbe il body vuoto e i messaggi parcheggiati sarebbero indiagnosticabili.
Sentry riceve comunque l'eccezione completa (loggata a Error).

La porta di messaggistica è la 8081; si cambia con il parametro `port` di `MapMessaging`.

### Servizi da DI, controllati all'avvio

I servizi che un handler prende dalla DI si risolvono solo quando arriva il messaggio.
`MapMessaging` controlla quindi già all'avvio che siano registrati:

- i parametri `[FromServices]` e `[FromKeyedServices]` degli handler, tranne gli opzionali
  (nullable o con un default: Minimal API passa `null`). Quelli di `AddJob` anche nel servizio,
  dove il job non ha rotta: il pod del CronJob costruisce lo stesso container;
- i validator di `AddValidator<T>()`.

Se ne manca qualcuno lancia un'`InvalidOperationException` che li elenca tutti, con rotta e
parametro, e il servizio non parte:

- un pod nuovo non diventa ready, invece di rispondere 500 a ogni messaggio di quelle rotte;
- un `--run-job` fallisce prima di eseguire il job.

Il controllo non istanzia nulla (nessun DbContext, nessuna connessione): guarda solo se il tipo è
registrato. Non gira nella generazione OpenAPI in build (`-p:OpenApiGenerateDocumentsOnBuild=true`,
stage `openapi-document`): lì mancano le env del pod e con loro le registrazioni che ne dipendono
(es. Redis solo con `REDIS_CONFIGURATION`).

Le dipendenze *dei* servizi registrati, cioè i loro costruttori, le controlla `ValidateOnBuild`
di ASP.NET. È attivo di default solo con `ASPNETCORE_ENVIRONMENT=Development`, mentre i pod
girano con `live` e `develop`. Per averlo anche lì, in `Program.cs` prima di `builder.Build()`:

```csharp
builder.Host.UseDefaultServiceProvider(options =>
{
    options.ValidateOnBuild = true; // ogni servizio registrato ha le sue dipendenze
    options.ValidateScopes = true;  // nessuno scoped (es. DbContext) dentro un singleton
});
```

- `Build()` fallisce elencando i servizi non costruibili, anche nella generazione OpenAPI in
  build: una registrazione che dipende da una env assente in pipeline può quindi rompere il deploy.
- `ValidateScopes` vale anche a runtime: risolvere uno scoped da `app.Services`, fuori da uno
  scope, lancia invece di restituire un'istanza mai rilasciata.

## Job schedulati (`AddJob`)

```csharp
messaging.AddJob("cleanup", Cleanup.Handle);   // il nome di jobs.cleanup in deployment.yml
```

Lo schedule sta in `deployment.yml`, sotto `jobs.<nome>`: ogni schedule diventa un CronJob k8s
che avvia l'immagine del servizio con `--run-job <nome>` (vedi
[Da riga di comando](#da-riga-di-comando---run-job)).

- Il nome è quello del file: lettere minuscole, cifre e `-`, prima una lettera.
- Il servizio non espone il job: nessuna rotta sulla porta di messaggistica, nessuna voce in
  `/_init`. La rotta `/_job/<nome>` esiste solo nel processo `--run-job`, dove non ascolta
  nessuno.
- Lo stesso handler può essere anche un subscriber pub/sub con lo stesso nome, per avviare il
  job da un messaggio: le rotte sono diverse.
- Niente payload: il job gira senza body. Un parametro dell'handler letto dal body fa fallire
  il run (exit code `1`) senza chiamare l'handler.
- Niente `AddValidator` dopo `AddJob` (non compila): non c'è un messaggio da validare.

### Da riga di comando (`--run-job`)

Un job gira fuori dal broker, in un Job k8s o da shell. In `Program.cs`, al posto di `app.Run()`:

```csharp
return await app.RunMessagingAsync();
```

Senza argomenti il servizio parte come sempre. Con `--run-job <nome>` (o `--run-job=<nome>`)
esegue quel job nel processo e restituisce l'exit code:

```
dotnet CartService.dll --run-job cleanup
```

- Chiama la rotta `/_job/<nome>`, mappata solo in questo processo, senza body. L'handler ha lo
  stesso scope DI (DbContext, `IMessagingClient`, ...), lo stesso binding e la stessa gestione
  550/500 di un messaggio.
- Non parte nient'altro: niente Kestrel, niente hosted service, niente `/_init`. Nessuna porta
  aperta, nessun messaggio consumato dalle code.
- Exit code:
  - `0`: handler completato (2xx);
  - `1`: handler fallito (fault 550, eccezione, run annullato);
  - `2`: nessun job con quel nome.

  Un servizio che manca in DI ferma il processo già in `MapMessaging`, prima del job, con
  un'eccezione non gestita (exit code diverso da 0): vedi
  [Servizi da DI, controllati all'avvio](#servizi-da-di-controllati-allavvio).
- SIGTERM e Ctrl+C annullano il `CancellationToken` dell'handler (un secondo segnale termina il
  processo): un handler che lo ignora arriva in fondo.
- Se `Program.cs` è rimasto su `app.Run()`, `--run-job` non viene ignorato: il servizio si
  ferma appena avviato, con exit code `2` e un log critico, invece di restare in ascolto (un Job
  k8s resterebbe appeso fino a `activeDeadlineSeconds`).

Nel pod di un Job k8s:

- `IMessagingClient` passa comunque dal sidecar: serve `sidecarmq` con `ENABLE_CONSUME=0` (solo
  publish: non legge `/_init` e non si aggancia alle code), come sidecar nativo (`initContainers`
  con `restartPolicy: Always`), altrimenti il Job non termina mai;
- servono gli stessi env del Deployment (connection string, Redis, Sentry, ...);
- per le tracce Datadog serve anche `DD_TRACE_OTEL_ENABLED=true`. Il run apre uno span radice
  `messaging.job` (resource `<nome>`, dall'`ActivitySource` `PhotoSiMessaging`) e query e publish
  dell'handler ne diventano figli. Un run fallito marca lo span in errore con la
  risposta del filtro (`<Tipo>: <messaggio>` o il fault 550). Senza la variabile manca la radice,
  e ogni query e ogni publish diventa una traccia a sé: qui mancano lo span del sidecar che
  consuma il messaggio (`sidecar.consume_pubsub`) e quello della richiesta ASP.NET;
- le chiamate verso Solace fatte dal job finiscono nella stessa traccia, con quello che
  succede a valle:
  - RPC: il sidecar apre `sidecar.request`, figlio della chiamata HTTP dell'app; dall'altra
    parte seguono `sidecar.consume_rpc` e gli span del servizio chiamato;
  - publish: il sidecar non apre span suoi (come sempre), ma il contesto viaggia nel messaggio,
    e il `sidecar.consume_pubsub` di ogni consumer si aggancia sotto la publish del job;
- per avere gli span `sidecar.request`, il sidecar del Job vuole le stesse env Datadog del
  sidecar del Deployment: `DD_TRACE_ENABLED=true`, `DD_TRACE_AGENT_HOSTNAME` (IP del nodo),
  `DD_SERVICE=sidecar:<servizio>`, `DD_ENV`. Senza, il contesto passa comunque e manca solo
  quello span.

## Deployment

Richiede il container `sidecarmq` nello stesso pod. Esponi **solo la porta pubblica** sul
Service Kubernetes: gli endpoint di `MapMessaging` rispondono sulla porta di messaggistica
(default 8081), che il sidecar chiama via `localhost` — restano irraggiungibili dall'esterno.

Env: `SIDECAR_URI`, il bridge del sidecar per il client (default `http://localhost:8005`).
