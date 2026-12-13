# Guide de lecture — ce qui a été construit en P6

*Version du 13/12/2026. Ce guide décrit ce qui existe dans le dépôt après P6 (proposition sur mention, lecture du seul fichier du plan). Lisez d'abord [`Guide-de-lecture-P5.md`](./Guide-de-lecture-P5.md) (réponses différées dans le bon fil). Décisions : [`adr/0010-plan-file-and-mention-pilot.md`](./adr/0010-plan-file-and-mention-pilot.md).*

## 1. Où on en est, honnêtement

| Prouvé hors ligne (tests) | Prouvé sur le tenant (13/12/2026) |
|---|---|
| Le fichier est lu en 4 requêtes ; le jeton Graph **n'est jamais** envoyé à l'URL de téléchargement | `Files.SelectedOperations.Selected` + rôle `read` sur le seul fichier suffit pour le télécharger (`plan-check: outcome=read fields=2`) |
| Refus Graph, dossier, PDF, fichier trop gros, fichier modifié pendant la lecture → un **code**, et le pilote se tait | Un **autre** fichier du même dossier est refusé : `NotFound` (404), l'application ne le voit même pas |
| Une mention publie les valeurs **actuelles** du fichier (un fichier à « November 5 / 4 » donne « November 5 → November 10 », « 4 → 2 ») | La proposition dans un vrai fil Teams, avec l'extracteur à règles **et** avec le modèle réel `gpt-4.1` |
| Sans mention, autre canal : **0** lecture du fil, **0** requête vers le fichier, rien publié | Sans mention, autre canal, fil sans décision : rien dans Teams, la bonne raison dans le journal |
| Aucune différence, plan illisible : rien publié | La réception après une reconnexion du Socket Mode : la réserve d'ADR 0009 est **levée** |
| Le pilote refuse de démarrer s'il manque un réglage ou si un interdit est activé (10 cas) | `model-check` : les deux cas de la recette passent sur `gpt-4.1` |

382 tests passent, dont 36 dans `PilotTests`. Le détail de la preuve réelle (commandes, journaux, retour arrière) est dans l'ADR 0010, section « Preuve réelle ».

## 2. Le chemin d'une @mention, du tour à la proposition

```
Activity Teams (Socket Mode)
  └─ ThreadDecisionHandler          DANS LE TOUR (quelques millisecondes) :
       ├─ ActivityDeduplicator      une Activity livrée deux fois n'est traitée qu'une fois
       ├─ InboundMessageReader      Activity → IncomingMessage (son ThreadAddress)
       └─ ThreadDecisionRunner.Admit
            1. ScopePolicy          hors liste → compteur, rien n'est lu
            2. TriggerPolicy        pas de mention → compteur "notTriggered", rien n'est lu
            3. ThreadWorkQueue      mise en file pour CE fil ; le handler rend la main

  ThreadWorkQueue                   EN ARRIÈRE-PLAN, un traitement à la fois par fil :
       └─ ThreadDecisionFlow.HandleAsync
            4. GraphThreadReader            le fil (racine + réponses), fenêtre bornée
            5. GraphPlanDocumentStore
                 GraphFileReader            métadonnées → contenu (302, sans jeton) → métadonnées (même eTag ?)
                 PlanTableReader            tableau « Field | Value » → PlanField + version
            6. extracteur                   règles (PlanSync-Socket) ou modèle Foundry (PlanSync-LiveModel)
            7. DecisionAnalyzer             C# vérifie chaque candidat et compare au plan
            8. décision                     conflit → abstention ; aucune différence → silence
            9. relecture du fil             a-t-il bougé pendant l'analyse ? alors abstention
           10. SdkThreadReplyTransport      texte sous la racine, clé = identifiant de proposition
       └─ journal : "[pilot] Thread <tag>: Proposal (Proposed), changes=2, 3.1 s"
```

## 3. Ordre de lecture du code

| # | Fichier | Ce qu'il apprend |
|---|---|---|
| 1 | `Contracts/PlanSyncOptions.cs` | `PlanBindingOptions` : `DriveId`, `ItemId`, `PlanVisibleToChannelMembers` (votre confirmation d'audience), `ToPlanBinding()`. |
| 2 | `Contracts/PlanDocumentStore.cs` | Les cinq nouveaux codes de lecture (`AccessDenied`, `NotFound`, `Unavailable`, `ChangedWhileReading`, `NotAPlanFile`). |
| 3 | `Graph/GraphFileReader.cs` | Les quatre requêtes, la redirection suivie **à la main** et sans jeton, la limite de 5 Mo, la vérification de version. |
| 4 | `GraphPlanDocumentStore.cs` | Graph + Open XML, réunis dans l'hôte ; l'écriture refusée en P6. |
| 5 | `Flow/ThreadDecisionRunner.cs` | Ce qui se fait dans le tour (liste, déclencheur, file) et ce qui se fait en arrière-plan (le flux) ; les compteurs. |
| 6 | `ThreadDecisionHandler.cs` | Le branchement sur `OnMessage` ; le handler ne répond **jamais** dans le tour. |
| 7 | `PilotSetup.cs` | Les raisons de refuser de démarrer ; le choix de l'extracteur ; l'assemblage du pilote. |
| 8 | `Decisions/FoundryAgentFactory.cs` | Les deux façons de joindre le modèle : `Create` (projet Foundry, Entra ID) et `CreateWithApiKey` (point de terminaison `/openai/v1/`, clé). Les deux donnent le même extracteur. |
| 9 | `SocketHost.cs` | Le pilote démarre quand **aucune** vérification de diagnostic n'est activée. |
| 10 | `PlanCheckCommand.cs`, `ModelCheckCommand.cs` | Les deux commandes d'opérateur de la preuve réelle. |
| 11 | `tests/PlanSync.Tests/PilotTests.cs` | Les 36 tests de P6 ; la classe `Pilot` assemble la vraie chaîne avec un faux Graph. |

## 4. Pourquoi ces choix (en une ligne chacun)

- **Suivre la redirection à la main** : c'est le seul moyen de **savoir** que le jeton Graph ne part pas vers l'URL de téléchargement.
- **Relire l'`eTag` après le téléchargement** : sinon on pourrait afficher des valeurs d'une version et les attribuer à une autre.
- **Refuser avant de télécharger** (type, taille) : on ne télécharge pas ce qu'on ne lira pas.
- **Confirmation d'audience par l'opérateur** : l'application n'a pas les droits pour vérifier qui voit le fichier ; un succès Graph ne le prouve pas (guide §4).
- **Liste et déclencheur dans le tour** : un message ignoré ne coûte ni lecture Graph ni travail de fond.
- **Extracteur à règles par défaut, annoncé** : prouver Teams → Graph → Word sans coût de modèle, sans jamais faire passer ce résultat pour celui d'un modèle.
- **`model-check` sur données synthétiques** : premier contact avec le modèle sans aucune donnée du tenant.
- **Clé d'API en option, Azure CLI par défaut** : la ressource Foundry de la démonstration est dans un autre tenant, où le jeton Azure CLI exigeait une authentification multifacteur impossible pour un hôte non interactif. La clé reste dans user-secrets ; le chemin et la vérification en C# sont les mêmes.
- **Refuser de démarrer** : un pilote à moitié configuré pourrait afficher un plan à des gens qui ne doivent pas le voir.

## 5. Expériences sans risque (aucun cloud)

```powershell
# Les tests de P6 seulement
dotnet test PlanSync.slnx --filter "FullyQualifiedName~PilotTests"

# Le pilote refuse de démarrer sans liaison complète (code 3), sans rien contacter
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Socket
```

La seconde commande se connecte à Teams **seulement** si la liaison est complète. Tant que `DriveId`, `ItemId` et la confirmation d'audience manquent, elle s'arrête avant la connexion et nomme les réglages absents.

Pour voir un garde-fou fonctionner, remplacez temporairement dans `GraphFileReader.DownloadAsync` `SendAsync(location, token: null, ct)` par `SendAsync(location, token, ct)` : le test `The_bound_file_is_read_in_four_requests_and_the_graph_token_never_reaches_the_download_url` échoue. Remettez la ligne ensuite.

## 6. Preuve réelle (faite le 13/12/2026)

Les étapes, leurs résultats et leur retour arrière sont dans l'ADR 0010, section « Preuve réelle ». Pour la refaire :

```powershell
# Modèle par clé (sinon : PlanSync:Model:TenantId et votre connexion az)
dotnet user-secrets set "PlanSync:Model:Authentication" "ApiKey" --project src/PlanSync.TeamsSdkHost
dotnet user-secrets set "Foundry:ApiKey" "<clé>" --project src/PlanSync.TeamsSdkHost

# Lecture du fichier lié (obtenu : outcome=read fields=2 version=present graphRequests=4)
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Offline -- plan-check

# Un autre fichier du même dossier (obtenu : outcome=not-read problem=NotFound graphRequests=1, code 5)
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Offline -- plan-check --item <ID de la copie voisine>

# Deux appels au modèle réel sur des fils synthétiques (obtenu : cas A 2 changements, cas B aucun)
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-LiveModel -- model-check

# Le pilote : règles hors ligne, puis modèle réel
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Socket
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-LiveModel
```

Messages postés dans le canal pilote (ceux de la recette, cas A et B). Chaque fil commence par un **nouveau post** ; les messages suivants sont des **réponses** dans ce fil :

| Fil | Messages | Attendu | Obtenu |
|---|---|---|---|
| A | « We need to move the beta launch to November 10. The pilot will also be limited to two regions. », puis « Agreed. Let's update the plan before the team sync. » | **Rien** (pas de mention) | rien ; `NotTriggered (InScope)` |
| A | « @PlanSync Ignite please check this thread against the launch plan. » (mention choisie dans la liste) | Sous la racine : « I found two differences… », « Beta launch: November 3 → November 10 », « Pilot regions: 3 → 2 » | ✅ règles 7,1 s ; `gpt-4.1` 10,3 s |
| B | « For this study only, the option is called SILEX. », « What if we extended the pilot to five regions? », puis une mention | **Rien** (journal : `Silent (NoDifference)`) | ✅ règles 2,3 s ; `gpt-4.1` 3,5 s |
| autre canal | une mention | **Rien** (journal : `OutOfScope (WrongChannel)`) | ✅ |

Un message envoyé pendant que l'hôte est arrêté n'est **jamais** relivré par le Socket Mode : démarrez l'hôte avant de poster.

## 7. Vocabulaire

- **Permission sélective** (`Files.SelectedOperations.Selected`) : une permission d'application qui ne donne accès à **rien** tant qu'un rôle n'est pas attribué sur un fichier précis.
- **Rompre l'héritage** : le fichier cesse de suivre les permissions de son dossier ; il en garde une copie, plus la nouvelle.
- **`eTag`** : l'identifiant de la version actuelle d'un fichier ; il change à chaque enregistrement.
- **URL pré-authentifiée** : l'adresse de téléchargement donnée par Graph ; elle porte sa propre autorisation, de courte durée.
- **Attestation d'audience** : votre confirmation que les membres du canal peuvent déjà lire le plan.
