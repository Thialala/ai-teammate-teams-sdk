# Guide de lecture — ce qui a été construit en P5

*Version du 13/12/2026. Ce guide décrit ce qui existe dans le dépôt après P5 (réponses différées dans le bon fil), y compris les preuves obtenues sur le tenant de test. Lisez d'abord [`Guide-de-lecture-P4.md`](./Guide-de-lecture-P4.md) (lecture RSC d'un fil). Décisions et preuves : [`adr/0009-thread-replies.md`](./adr/0009-thread-replies.md).*

## 1. Où on en est, honnêtement

| Prouvé sur le tenant de test | Prouvé hors ligne seulement (tests) | Pas encore prouvé |
|---|---|---|
| Mention dans un **message racine** → réponse **5 s plus tard**, depuis l'arrière-plan, **sous la racine** ; Graph la retrouve parmi les réponses (`placement=UnderTheRoot`) | Une adresse incomplète ou un `conversation.id` complet est **refusé** avant tout envoi | Que l'hôte reçoive encore les messages **après une reconnexion** du Socket Mode (voir ci-dessous) |
| Mention dans une **réponse** → réponse sous la **même** racine | Une clé d'idempotence = une publication, jamais pour un autre fil | Cartes, progression, clic et carte partagée dans le fil (P7, P8) |
| Deux fils : tags différents, numérotation propre à chaque fil, aucun mélange | Deux mentions rapprochées d'un fil traitées **une par une** ; fils entrelacés (8 fils × 25 travaux) | Test UX Ignite (« P5b ») : reporté à P6 |
| Mention dans un autre canal → `OutOfScope (WrongChannel)`, aucune réponse | Aucun code ayant accès au SDK Teams n'appelle `SendAsync` | |
| L'identifiant renvoyé par Teams est celui que Graph liste | 344 tests, dont 27 dans `ThreadTransportTests` | |

**Constat à suivre.** Après la troisième réponse, les trois régions du Socket Mode se sont reconnectées d'elles-mêmes. Ensuite, l'hôte n'a plus rien reçu, alors que des mentions ont été envoyées deux fois. Soit ces messages sont tombés pendant la coupure (le Socket Mode ne relivre jamais), soit les sockets « prêtes » ne recevaient plus rien. C'est à vérifier au début de P6 (ADR 0009).

## 2. Le chemin d'une @mention, du tour à la réponse différée

```
Activity Teams (Socket Mode)
  └─ ThreadReplyCheckHandler        DANS LE TOUR (quelques millisecondes) :
       ├─ ActivityDeduplicator      une Activity livrée deux fois n'est traitée qu'une fois
       ├─ InboundMessageReader      Activity → IncomingMessage (son ThreadAddress : tenant, équipe, canal, racine, serviceUrl)
       └─ ThreadReplyCheck.Admit
            1. ScopePolicy          hors liste → compteur, rien en file
            2. @mention ?           non → compteur "passive"
            3. ThreadWorkQueue      mise en file pour CE fil, puis le handler rend la main (Activity acquittée)

  ThreadWorkQueue                   EN ARRIÈRE-PLAN, un travail à la fois par fil :
       └─ ThreadReplyCheck.RunAsync (n'utilise que l'adresse capturée à l'étape 3)
            4. attente de 5 s
            5. SdkThreadReplyTransport
                 ThreadReplyAddressCheck   adresse incomplète → refus, RIEN n'est envoyé
                 idempotence               une clé = une publication
                 TeamsBotApplication.ReplyAsync(canal, racine, texte, serviceUrl du fil)
            6. GraphThreadReader    relit le fil : le message publié est-il une réponse de CETTE racine ?
       └─ journal : placement=UnderTheRoot | NotFoundUnderTheRoot | NotVerifiable
```

## 3. Ordre de lecture du code

| # | Fichier | Ce qu'il apprend |
|---|---|---|
| 1 | `Contracts/ThreadAddress.cs` | `ThreadKey` (application, tenant, équipe, canal, racine) identifie un fil ; `ThreadAddress` y ajoute l'adresse de service. |
| 2 | `Contracts/Transport.cs` | Le contrat `IThreadReplyTransport` : répondre **dans un fil**, avec une clé d'idempotence ; rien d'autre. |
| 3 | `Teams/ThreadReplyAddressCheck.cs` | Les sept raisons de refuser une adresse, et pourquoi on ne la « répare » jamais. |
| 4 | `Teams/SdkThreadReplyTransport.cs` | L'appel au SDK (`ReplyAsync` avec l'adresse de service explicite), l'idempotence, l'absence de nouvel essai automatique. |
| 5 | `Flow/ThreadWorkQueue.cs` | Une file par fil : ordre, parallélisme entre fils, limite d'attente, arrêt propre. |
| 6 | `Flow/ThreadReplyCheck.cs` | Les six étapes, le tag du fil, la numérotation propre à chaque fil, la vérification de place par Graph. |
| 7 | `ThreadReplyCheckHandler.cs` | Le branchement sur `OnMessage` : le handler ne répond **jamais** dans le tour. |
| 8 | `SocketHost.cs` | Une seule vérification à la fois (`EnabledChecks`) ; la liste autorisée est exigée pour les deux vérifications qui lisent Graph ; la file vit aussi longtemps que l'hôte. |
| 9 | `tests/PlanSync.Tests/ThreadTransportTests.cs` | Les 27 tests de P5 ; `CheckHarness` simule Teams (un message publié devient une réponse du fil) et Graph (`FakeThreadStore`). |
| 10 | `tests/PlanSync.Tests/ArchitectureTests.cs` | La règle « jamais de `SendAsync` » dans le code qui a accès au SDK Teams. |

## 4. Pourquoi ces choix (en une ligne chacun)

- **Répondre en arrière-plan** : le produit lira Graph, appellera le modèle et lira Word ; cela ne tient pas dans le délai d'un tour (25 s en Socket Mode).
- **`ReplyAsync` au niveau application, pas `ctx.ReplyAsync`** : en arrière-plan, le tour est fini ; seule l'adresse mémorisée reste.
- **Toujours passer l'adresse de service** : avec `null`, le SDK prend la dernière vue, peut-être celle d'un autre fil (une autre région).
- **Jamais `SendAsync`** : sans chaîne de réponse, il publie un nouveau message dans le canal. C'est exactement ce que le guide interdit (§3).
- **Refuser plutôt que réparer** : une adresse sans racine n'a pas de bonne réponse ; deviner, c'est risquer de publier au mauvais endroit.
- **Pas de nouvel essai automatique** : après un délai dépassé, la réponse existe peut-être déjà ; un second envoi la dupliquerait.
- **Vérifier la place par Graph** : ne pas croire le SDK sur parole ; relire le fil et constater que le message est bien une réponse de la racine.
- **Un tag de fil plutôt que les identifiants** : on distingue les fils dans Teams et dans les journaux sans exposer d'identifiant.

## 5. Expériences sans risque (aucun cloud)

```powershell
# Les tests de P5 seulement
dotnet test PlanSync.slnx --filter "FullyQualifiedName~ThreadTransportTests"

# La règle « jamais de SendAsync »
dotnet test PlanSync.slnx --filter "FullyQualifiedName~ArchitectureTests"
```

Pour voir un garde-fou fonctionner, remplacez temporairement la ligne `ThreadReplyAddressCheck.EnsureReplyable(target, appId);` de `SdkThreadReplyTransport.ReplyAsync` par `_ = appId;` (la supprimer seule ne compile pas : les avertissements sont des erreurs). 8 tests échouent : les 7 cas de `A_broken_address_is_refused_before_anything_is_sent` et `A_refused_address_is_reported_and_nothing_is_posted_or_read`. Remettez la ligne ensuite.

## 6. Expérience avec le tenant (faite le 13/12/2026, sur votre accord)

Une seule instance, démarrée **avant** toute mention : un message envoyé pendant que l'hôte est arrêté n'est jamais relivré.

```powershell
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-ThreadCheck
```

| # | Dans Teams (canal pilote, sauf indication) | Attendu |
|---|---|---|
| 1 | Nouveau message racine (fil A) avec @mention | ~5 s plus tard, une réponse **sous la racine A** : « reply 1 » ; journal `placement=UnderTheRoot` |
| 2 | Réponse dans le fil A avec @mention | « reply 2 », « a mention in a reply », sous la racine A |
| 3 | Deux @mentions rapides dans le fil A | « reply 3 » puis « reply 4 », à environ 5 s d'écart (un travail à la fois) |
| 4 | Nouveau fil B avec @mention, puis une @mention dans A juste après | B reçoit « reply 1 » avec un **autre tag** ; A continue sa numérotation ; aucun message hors de son fil |
| 5 | @mention dans un **autre** canal | `OutOfScope (WrongChannel)`, aucune réponse |

Résultat : étapes 1, 2, 4 (fil B) et 5 réussies, toutes avec `placement=UnderTheRoot` ; étapes 3 et 4 (mention dans A après B) non reçues par l'hôte. Le détail est dans l'ADR 0009.

Conseil pratique : une @mention valide est le nom **choisi dans la liste** qui s'affiche quand on tape `@` ; il apparaît surligné. Le texte « @PlanSync » tapé à la main n'est pas une mention.

## 7. Vocabulaire

- **L1 / L2** : niveau 1 = message racine du canal ; niveau 2 = réponse sous une racine. PlanSync ne publie **qu'en L2**.
- **Réponse différée** : une réponse envoyée après la fin du tour, depuis une tâche de fond.
- **Adresse de service (`serviceUrl`)** : l'adresse régionale du service Teams qui a livré l'Activity ; la réponse doit y retourner.
- **Clé d'idempotence** : un nom unique pour « cette publication » ; la redemander ne publie pas une seconde fois.
- **Tag de fil** : six caractères qui identifient un fil sans révéler ses identifiants.
