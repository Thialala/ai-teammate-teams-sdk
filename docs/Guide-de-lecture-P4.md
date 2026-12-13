# Guide de lecture — ce qui a été construit en P4

*Version du 13/12/2026. Ce guide décrit ce qui existe dans le dépôt après P4 (lecture RSC d'un fil), y compris les preuves obtenues sur le tenant de test. Lisez d'abord [`Guide-de-lecture-P3.md`](./Guide-de-lecture-P3.md) (connexion Teams). Décisions, principaux et preuves : [`adr/0008-rsc-thread-read.md`](./adr/0008-rsc-thread-read.md).*

## 1. Où on en est, honnêtement

| Prouvé sur le tenant de test | Pas encore prouvé |
|---|---|
| Manifeste réel v1.0.4 conforme : portée `team`, un seul droit RSC `ChannelMessage.Read.Group`, `webApplicationInfo.id` = bot, `supportsChannelFeatures: tier1` (exigé par Teams) | Refus de Graph pour une **équipe sans consentement** (4b) |
| **Réception passive** : un message sans mention est livré et seulement compté (`passive=1`) | Refus de Graph pour une **autre identité** (4c) |
| **Lecture de la racine** (`read=1`) puis **des réponses** (`read=3, usable=2`, la réponse du bot est exclue) après une @mention | Le dialogue de consentement du propriétaire (Teams ne l'a pas affiché ; le consentement est pourtant effectif) |
| **Refus hors liste** : @mention dans un autre canal → `OutOfScope (WrongChannel)`, aucune réponse | |
| `graph-check` : `root=read replies=3 complete=True`, en 2 requêtes | |
| 312 tests, dont 41 dans `RscReadTests` | |

P4 **n'analyse rien** : la réponse dans le fil ne contient que des comptes.

## 2. Le chemin d'un message, de Teams à Graph

```
Activity Teams (Socket Mode)
  └─ ThreadReadCheckHandler      dédoublonnage, puis :
       └─ InboundMessageReader   Activity → IncomingMessage (tenant, équipe, canal, racine, expéditeur)
            └─ ThreadReadCheck
                 1. ScopePolicy      hors liste → compteur, silence, AUCUN appel Graph
                 2. @mention ?       non → compteur "passive", silence
                 3. GraphThreadReader racine + réponses (jeton du bot)
                    ThreadWindowBuilder la même fenêtre autorisée qu'en P2
       └─ réponse dans le fil : « N message(s) read, U usable. Nothing was analysed or stored. »
```

## 3. Ordre de lecture du code

| # | Fichier | Ce qu'il apprend |
|---|---|---|
| 1 | `Contracts/PlanSyncOptions.cs` | `ThreadReadCheckEnabled` (faux par défaut) et `Binding` : la liste autorisée vient de la configuration ; `ToChannelScope()` renvoie `null` s'il manque une valeur. |
| 2 | `Context/ScopePolicy.cs` | Le verdict de périmètre. Tenant et équipe : GUID, insensibles à la casse. Canal : exact. |
| 3 | `Teams/InboundMessageReader.cs` | Quel champ de l'`Activity` donne quoi (`team.aadGroupId`, `channel.id`, `replyChain.id`…) et quand on rejette au lieu de deviner. |
| 4 | `Graph/GraphMessageMapper.cs` | Un `chatMessage` Graph devient un `ThreadMessage` : HTML retiré, type d'expéditeur, révision, suppression. |
| 5 | `Graph/GraphThreadReader.cs` | Les deux appels Graph, la pagination bornée, le `Retry-After`, la conversion des statuts en raisons. |
| 6 | `Flow/ThreadReadCheck.cs` | L'ordre des trois étapes et les compteurs. |
| 7 | `ThreadReadCheckHandler.cs` | Le branchement sur `OnMessage` et ce qui est journalisé (codes et compteurs seulement). |
| 8 | `BotGraphTokenSource.cs` | Le jeton Graph de l'identité du bot, via le `BotTokenProvider` du SDK (service **à clé** `"AzureAd"`). |
| 9 | `SocketHost.cs` | Refus de démarrer sans liste autorisée, ou si sonde et vérification sont toutes deux activées. |
| 10 | `GraphReadCheckCommand.cs` | L'outil d'opérateur qui lit un fil désigné et affiche racine / réponses séparément. |
| 11 | `tests/PlanSync.Tests/RscReadTests.cs` | Les 41 tests qui garantissent tout ce qui précède, avec un faux serveur Graph (`Support/FakeGraphHandler.cs`). |

## 4. Pourquoi ces choix (en une ligne chacun)

- **`team.aadGroupId` et pas `team.id`** : Graph attend le GUID du groupe ; `team.id` est un identifiant de conversation `19:…`.
- **`replyChain.id`** : c'est la racine du fil, aussi pour une réponse. Pour un message racine, c'est son propre identifiant.
- **La liste autorisée avant la mention** : un message d'un autre canal ne déclenche **aucune** lecture, même s'il mentionne PlanSync.
- **Mention seule** : en P4, la réception passive n'est que comptée, pour la distinguer du traitement.
- **`graph-check` sans liste autorisée** : pour prouver que c'est **Graph** qui refuse une équipe non consentie, et pas notre propre filtre.
- **Pas de SDK Graph** : deux requêtes GET suffisent ; `HttpClient` est plus simple à lire et à tester.

## 5. Expériences sans risque (aucun cloud)

```powershell
# Les tests de P4 seulement
dotnet test PlanSync.slnx --filter "FullyQualifiedName~RscReadTests"

# Usage de graph-check (sans argument : affiche l'usage, code 3, ne contacte rien)
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Offline -- graph-check

# Clés présentes dans user-secrets (noms seulement)
dotnet user-secrets list --project src/PlanSync.TeamsSdkHost | ForEach-Object { ($_ -split ' = ', 2)[0] }
```

La liste autorisée attend trois clés dans `user-secrets` : `PlanSync:Binding:TenantId`, `PlanSync:Binding:TeamId` (GUID de l'équipe) et `PlanSync:Binding:ChannelId` (`19:…@thread.tacv2`).

## 6. Expériences avec le tenant (dans l'ordre, chacune sur votre accord)

1. **Mise à niveau du manifeste** de l'application `PlanSync Ignite`, avec la CLI. On télécharge d'abord le manifeste actuel (hors du dépôt) pour savoir d'où l'on part. Les commandes exactes et leurs pièges sont dans [`appPackage/README.md`](../appPackage/README.md) : pas de `--dry-run` ni de `--version` utilisable sur `teams app update`, ressource en `api://…`, **garder** `supportsChannelFeatures: tier1`.

   Ensuite, on télécharge le manifeste **hors du dépôt** et on rejoue les règles :

   ```powershell
   $env:PLANSYNC_ACTUAL_MANIFEST = "$env:TEMP\plansync-manifest.json"
   dotnet test PlanSync.slnx --filter "FullyQualifiedName~AppPackageTests"
   ```

2. **Information des membres** de l'équipe de test, puis **mise à niveau et consentement** par le propriétaire de l'équipe, dans Teams.
3. **Profil `PlanSync-RscCheck`** :
   ```powershell
   dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-RscCheck
   ```
   Attendu :
   - un message **sans** mention dans le canal pilote → journal `PassiveCounted (InScope). Counters: passive=1`, aucune réponse ;
   - une @mention dans le canal pilote → réponse dans le fil avec les comptes ;
   - une @mention dans un **autre** canal → `OutOfScope (WrongChannel)`, aucune réponse, aucun appel Graph.
4. **`graph-check`** :
   - sur le fil pilote → `root=read`, puis les réponses, prouvées séparément ;
   - sur une équipe **non consentie** → `issue=Forbidden` attendu ;
   - avec une **autre identité** (variables d'environnement, une seule exécution) → refus attendu.

## 7. Vocabulaire

- **RSC (Resource-Specific Consent)** : droit accordé par le **propriétaire d'une équipe** à une application, pour cette équipe seulement. Ici : lire les messages de ses canaux standard.
- **Liste autorisée** : le seul tenant, la seule équipe et le seul canal où PlanSync a le droit d'agir (`PlanBinding` / `PlanSync:Binding`).
- **Réception passive** : Teams livre aussi les messages sans mention grâce à la RSC. La recevoir ne veut pas dire la traiter.
- **Racine du fil** : le premier message d'une conversation de canal ; les réponses sont « en dessous » (niveau L2).
- **Jeton application** : jeton Graph obtenu par l'application elle-même, sans utilisateur connecté.
