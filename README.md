# PlanSync — Teams SDK et CLI · Ignite

Application « coéquipier » pour Microsoft Teams, en **C# / .NET 10**. Dans un canal standard, PlanSync repère une décision explicite qui contredit un plan de lancement Word, propose la modification **dans le même fil**, et ne l'applique qu'après le clic d'un approbateur vérifié. Sa qualité première : **savoir se taire**.

> Documents sources : [`PlanSync-TeamsSDK-Prompt.md`](./PlanSync-TeamsSDK-Prompt.md) (contraintes) et [`Guide-PlanSync-TeamsSDK-CLI.md`](./Guide-PlanSync-TeamsSDK-CLI.md) (conception, phases, recette).

## État d'avancement

> 📖 **Pour comprendre le code et les tests pas à pas :** [`docs/Guide-de-lecture-P1.md`](./docs/Guide-de-lecture-P1.md) (fondations), [`docs/Guide-de-lecture-P2.md`](./docs/Guide-de-lecture-P2.md) (cœur métier hors ligne), [`docs/Guide-de-lecture-P3.md`](./docs/Guide-de-lecture-P3.md) (connexion Teams), [`docs/Guide-de-lecture-P4.md`](./docs/Guide-de-lecture-P4.md) (lecture RSC d'un fil), [`docs/Guide-de-lecture-P5.md`](./docs/Guide-de-lecture-P5.md) (réponses différées dans le bon fil) puis [`docs/Guide-de-lecture-P6.md`](./docs/Guide-de-lecture-P6.md) (proposition sur mention, lecture du seul fichier du plan), [`docs/Guide-de-lecture-P7.md`](./docs/Guide-de-lecture-P7.md) (étapes de progression) et [`docs/Guide-de-lecture-P8.md`](./docs/Guide-de-lecture-P8.md) (carte, Review, Approve, écriture gardée).

| Phase | Contenu | État |
|---|---|---|
| P0 | Cadrage, faisabilité, conflits | ✅ validé |
| P1 | Solution .NET, tests, fichiers de référence locaux | ✅ terminé (voir `docs/adr/`) |
| P2 | Cœur métier hors Teams : lecture/écriture Word, fenêtre de fil, extraction, comparaison, approbation, 27 cas hors ligne | ✅ terminé (ADR 0006) |
| P3 | Connexion Teams en Socket Mode, sonde de connectivité, échec d'authentification journalisé sans contenu | ✅ terminé : réponse visible dans un fil Teams, y compris après redémarrage ; échec d'authentification propre (ADR 0007) |
| P4 | RSC : liste autorisée avant Graph, réception passive comptée, lecture racine + réponses, refus hors consentement | ✅ terminé avec deux réserves : réception passive, lecture de la racine et des réponses, et refus hors liste prouvés sur le tenant. Les refus côté Graph (équipe sans consentement, autre identité) ne sont pas prouvés (ADR 0008). |
| P5 | Fils : réponse différée en L2 sous la bonne racine, adresse vérifiée, un traitement à la fois par fil, aucun mélange | ✅ terminé : sur le tenant, une mention en racine ou en réponse reçoit sa réponse en arrière-plan, sous la bonne racine, et Graph le vérifie ; deux fils ne se mélangent pas. La sérialisation de mentions rapprochées n'est prouvée que hors ligne (ADR 0009). La livraison après une reconnexion du Socket Mode a été prouvée en P6 (ADR 0010). Test UX Ignite reporté (proposé en P6b). |
| **P6** | **Proposition en texte sur mention ; droit `read` sur le seul fichier du plan** | ✅ **terminé** : sur le tenant, le seul fichier du plan est lisible et son voisin invisible (`NotFound`) ; une mention propose les deux différences dans un vrai fil, avec l'extracteur à règles puis avec le modèle réel `gpt-4.1` ; sans mention, hors canal ou sans décision, rien (ADR 0010). |
| **P7** | **Étapes de progression sur une mention ; Stop respecté ; un seul repli** | ✅ **terminé** : sur le tenant, l'indicateur s'affiche sous la mention avec les trois étapes, et la réponse arrive dans le fil avec « Completed steps » ; sans différence, il disparaît sans message ; Stop donne `409 PlanConflict` et rien n'est publié ; le repli tient en un seul message. La preuve a corrigé deux défauts : la révision d'un message (une réaction ou un plan attaché n'est plus une modification) et le format du texte (Markdown étendu, lignes séparées, tout échappé). Visibilité pour un second utilisateur non prouvée (ADR 0011). |
| **P8** | **Carte de proposition, Review, Approve, écriture gardée du plan** | 🟡 **P8a terminé hors ligne (498 tests), P8b et P8c prouvés sur le tenant** : la réponse est une carte (tableau, Review changes, Approve) ; un clic est lu dans l'Activity authentifiée et reçoit une réponse privée ; seul un approbateur nommé (identifiant d'objet Entra) écrit, une fois, après revérification complète ; écriture par session d'envoi avec `If-Match`, issue incertaine tranchée par relecture, jamais réessayée (ADR 0012). P8b (sans écriture) : carte qui clôt le plan de progression, Approve grisé quand les écritures sont coupées, revue publiée dans le fil, refus d'un non-approbateur, carte remplacée pour tout le monde quand un message cité est modifié ; défaut corrigé : Teams n'envoie pas le GUID de l'équipe avec un clic. P8c (rôle `write` sur le seul fichier, `write-check`) : session gardée, `412` sur version périmée, voisin `404`, réécriture = une version ; défaut corrigé : un plan ouvert dans Word refuse l'envoi (`423`), désormais « Locked », rien écrit, Approve revient. Reste P8d (approbation de bout en bout), sur accord. |
| P9 → P10 | Mode passif, exploitation | à faire, une phase à la fois sur accord |

Aucun appel cloud n'est fait par défaut : l'application démarre en `Transport=Disabled`, ne se connecte à rien, n'écrit rien. Depuis P6, **le pilote branche le cœur métier sur Teams** (profils `PlanSync-Socket` et `PlanSync-LiveModel`) : mention seulement. Depuis P7, une mention affiche les trois étapes de progression natives de Teams pendant le traitement. Depuis P8a, la proposition est une **carte** ; « Approve » y reste **désactivé** tant que `PlanSync:WritesEnabled` vaut `false` (défaut) : seul le profil `PlanSync-Write` l'active, et l'hôte refuse alors de démarrer sans approbateur. Il refuse aussi de démarrer tant que la liaison (canal **et** fichier du plan) et la confirmation d'audience manquent. Trois profils de diagnostic se connectent aussi à Teams, chacun pour une seule vérification :
- `PlanSync-Probe` répond à une @mention par un texte fixe ;
- `PlanSync-RscCheck` relit le fil mentionné par Graph et ne répond que par des comptes ;
- `PlanSync-ThreadCheck` répond 5 s plus tard, en arrière-plan, sous la racine du fil mentionné, puis vérifie sa place par Graph.

> ⚠️ **Honnêteté sur P2.** Les 27 cas « hors ligne » passent avec un extracteur **à règles** écrit pour la recette : il valide la **chaîne** (périmètre → fenêtre → vérification → proposition → approbation → écriture), **pas la qualité d'un vrai modèle**. Les modes `live-model` et Teams de la grille des 27 cas restent `NOT_RUN`. Seuls les cas A et B de la recette ont été rejoués sur le modèle réel (`model-check`) et dans un vrai fil Teams (P6, ADR 0010).

## Structure

**Deux projets .NET seulement** : l'application et ses tests (pourquoi : [`docs/adr/0001`](./docs/adr/0001-solution-structure.md)). Les modules sont des **dossiers avec leur propre namespace** dans le projet applicatif.

| Emplacement | Namespace | Rôle |
|---|---|---|
| `src/PlanSync.TeamsSdkHost/Contracts/` | `PlanSync.Contracts` | Vocabulaire partagé (records, énumérations, interfaces). N'utilise aucun module ni SDK. |
| `src/PlanSync.TeamsSdkHost/Teams/` | `PlanSync.Modules.Teams` | Lecture d'une `Activity` en contexte de confiance (`InboundMessageReader`), vérification de l'adresse du fil, réponses différées en L2 (`SdkThreadReplyTransport`), cartes, clics (SDK Teams). |
| `src/PlanSync.TeamsSdkHost/Graph/` | `PlanSync.Modules.Graph` | Lecture d'**un** fil (racine + réponses), téléchargement et **remplacement gardé** (session d'envoi avec `If-Match`) du **seul** fichier du plan par Microsoft Graph, avec l'identité du bot. `HttpClient` seulement, aucun SDK. |
| `src/PlanSync.TeamsSdkHost/Context/` | `PlanSync.Modules.Context` | Fenêtre autorisée d'**un** fil, liste autorisée tenant / équipe / canal. |
| `src/PlanSync.TeamsSdkHost/Decisions/` | `PlanSync.Modules.Decisions` | Extraction de candidats (MAF + Foundry, ou extracteur à règles hors ligne) et comparaison typée en C#. |
| `src/PlanSync.TeamsSdkHost/PlanDocument/` | `PlanSync.Modules.PlanDocument` | Lecture/écriture du tableau Word (Open XML). |
| `src/PlanSync.TeamsSdkHost/Approval/` | `PlanSync.Modules.Approval` | Propositions, approbateurs, expiration, unicité de l'écriture ; les cartes Adaptive (`ProposalCards`) et toutes les phrases affichées (`ProposalText`). |
| `src/PlanSync.TeamsSdkHost/Progress/` | `PlanSync.Modules.Progress` | Les trois étapes de progression natives de Teams (`DecisionProgress`, `SdkProgressPlan`) et leur repli unique : les étapes listées dans la réponse. |
| `src/PlanSync.TeamsSdkHost/Flow/` | `PlanSync.TeamsSdkHost.Flow` | **Chef d'orchestre** (hôte) : enchaîne les modules dans l'ordre sûr. `ThreadDecisionFlow` (message → proposition), `ThreadDecisionRunner` (le pilote : tri dans le tour, flux en arrière-plan), `ApprovalFlow` (clic Approve → revérification → écriture), `ReviewFlow` (clic Review → revue dans le fil), `CardActionRunner` (le tour d'un clic : réponse privée, travail en file) et `ThreadWorkQueue` (un traitement à la fois par fil, en arrière-plan). Seul endroit qui connaît tous les modules. |
| `src/PlanSync.TeamsSdkHost/` (fichiers à la racine) | `PlanSync.TeamsSdkHost` | Hôte : choisit le mode de livraison (Socket ou HTTPS), assemble les modules (`PilotSetup`, `GraphPlanDocumentStore`), branche les handlers (`ThreadDecisionHandler`, `CardActionHandler`) et porte les commandes d'opérateur (`graph-check`, `plan-check`, `model-check`, `write-check`). |
| `tests/PlanSync.Tests/` | `PlanSync.Tests` | Tests xUnit ; `Support/` contient le Word synthétique, les faux (fil, Word, transport, modèle, horloge) et le banc d'essai. |
| `benchmark/` | | Jeu de recette de référence (cas, contrat d'extraction, fixture Word, grille). **Immuable.** |
| `appPackage/` | | Manifeste Teams de **référence** et règles de conformité. |
| `results/` | | Résultats mesurés : `offline-results.csv` (P2, 220 lignes). Aucun résultat Teams ni modèle réel n'y figure encore. |
| `docs/adr/` | | Décisions d'architecture : pourquoi, et ce qui reste à prouver. |

Règle d'or du code : le **modèle ne fait que proposer des candidats**. Tout le reste (comparaison, égalité de valeurs, autorisation, adresse du fil, écriture) est du C# déterministe et testé.

Règles de dépendance (vérifiées par `ArchitectureTests`) : un module n'utilise jamais un autre module ni l'hôte ; chaque SDK est confiné à ses dossiers (SDK Teams → `Teams/`, `Progress/`, hôte ; Agent Framework (`Microsoft.Agents`, `Microsoft.Extensions.AI`) et Azure → `Decisions/`, hôte ; Open XML → `PlanDocument/` seulement ; aucun SDK dans `Graph/`). Les modules ne se parlent donc que par `Contracts` ; c'est `Flow/` qui les relie.

## Prérequis vérifiés

.NET SDK 10.0.400 (épinglé dans `global.json`), Node 24 et Teams CLI 3.1.0 (utiles à partir de P3), git.

## Commandes

```powershell
# Compiler et lancer tous les tests (hors ligne, aucun cloud) : 498 tests
dotnet test PlanSync.slnx

# Seulement les 27 cas de recette hors ligne
dotnet test PlanSync.slnx --filter "FullyQualifiedName~OfflineBenchmarkTests"

# Régénérer results/offline-results.csv (PowerShell)
$env:PLANSYNC_WRITE_OFFLINE_REPORT = '1'
dotnet test PlanSync.slnx --filter "FullyQualifiedName~Writes_the_offline_results"
Remove-Item Env:PLANSYNC_WRITE_OFFLINE_REPORT
```

Pour le reste (restauration reproductible, hôte hors ligne) :

```powershell
# Restauration strictement reproductible (utilise les fichiers packages.lock.json)
dotnet restore PlanSync.slnx --locked-mode

# Lancer l'hôte : mode sûr par défaut, ne se connecte à rien
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Offline
```

Les fichiers de `benchmark/` sont versionnés et immuables : en cas de perte, `git restore benchmark/`.

Les profils suivants se connectent à Teams ou s'y préparent :
- `PlanSync-Socket` : **le pilote** (P6), avec l'extracteur **à règles** (aucun coût de modèle ; le journal le signale) ;
- `PlanSync-LiveModel` : le même pilote avec le **modèle réel** Foundry (votre connexion Azure CLI par défaut, ou une clé d'API si `PlanSync:Model:Authentication=ApiKey`) ; c'est aussi le profil de `model-check` ;
- `PlanSync-ProgressFallback` : le pilote à règles **sans** l'indicateur natif (`PlanSync__NativeProgressEnabled=false`), pour montrer le repli : la carte liste les étapes (P7) ;
- `PlanSync-Write` : le pilote à règles avec **écritures activées** (`PlanSync__WritesEnabled=true`, P8) : « Approve » remplace les valeurs du plan, une fois, après revérification. Exige au moins un approbateur et le droit `write` sur le seul fichier du plan ; ne le lancez que sur accord ;
- `PlanSync-Probe` : Socket Mode + sonde de connectivité (P3) ;
- `PlanSync-RscCheck` : Socket Mode + vérification de lecture RSC (P4) ;
- `PlanSync-ThreadCheck` : Socket Mode + vérification des réponses différées dans le bon fil (P5) ;
- `PlanSync-Https` : préparé, loopback seulement.

Commandes d'opérateur (une action, des codes et des comptes, puis fin ; aucune n'écoute Teams) :
- `graph-check` lit un fil désigné par Graph (P4) ;
- `plan-check` lit le fichier du plan lié ; `plan-check --item <id>` demande un autre fichier du même dossier pour prouver le refus (P6) ;
- `model-check` appelle le modèle réel sur deux fils **synthétiques** de la recette (P6, profil `PlanSync-LiveModel`) ;
- `write-check` prouve ce que l'ADR 0005 exige avant d'écrire (P8) : sans option, ouvre puis supprime une session d'envoi sur le fichier lié (aucune modification) ; `--stale` attend `412` ; `--item <id>` attend un refus sur un fichier voisin ; `--rewrite` renvoie les mêmes octets (une version de plus, même contenu) ; `--race <s>` ouvre une session, attend de voir votre enregistrement dans Word (au plus `<s>` secondes, 300 maximum), puis envoie ; `--race-self` fait la même course contre une seconde écriture de l'application. Les trois dernières créent des versions : seulement avec le droit `write` accordé (ADR 0012, résultats de P8c).

Ne les lancez que sur accord, avec les identifiants dans `dotnet user-secrets` (voir « Secrets »). `PlanSync-Offline` ne se connecte à rien.

## Ce que couvrent les tests de P8

| Fichier de test | Ce qu'il garantit |
|---|---|
| `CardTests` | Un bouton ne porte que son verbe et l'identifiant opaque ; Approve désactivé avec la raison quand les écritures le sont ; tableau Change \| Current \| Proposed ; plus aucun bouton hors de `Pending` ; carte approuvée : nom, date et heure pour chaque lecteur, version ; une valeur venue des gens ou du plan n'est jamais lue comme Markdown ; revue : messages cités, coupés, et lien ; lien non `https` jamais proposé. |
| `CardActionTests` | **Lecture du clic** : tout vient de l'Activity, sauf le verbe et l'identifiant ; racine par `replyChain` ou par un `conversation.id` exact ; sans GUID d'équipe (cas réel), l'équipe du canal lié pour un clic venu de ce canal et de ce tenant seulement ; forme d'un clic journalisée sans aucune valeur ; verbe inconnu, identifiant mal formé, hors canal, sans message cliqué → rejet ; sans identité Entra → jamais approbateur. **Tour du clic** : approbateur → réponse immédiate, écriture en arrière-plan ; non-approbateur, écritures désactivées, carte expirée → réponse privée, rien en file ; hors canal lié → la proposition n'est pas cherchée ; revue demandée une fois ; file pleine → réservation rendue. |
| `FlowTests` | (ajouts) Carte « Applying » puis « Approved » pour tous ; service injoignable → rien écrit, Approve revient ; issue incertaine → jamais réessayée, la carte renvoie à l'historique ; mise à jour de carte en échec → toujours une seule écriture ; revue publiée une fois, quel que soit le cliqueur ; revue sur un message modifié → proposition fermée, rien cité ; revue en échec → redemandable. |
| `PlanWriteTests` | Contre un faux SharePoint qui applique `If-Match` : session gardée par la version de la proposition, envoi unique **sans** jeton Graph ; fichier enregistré depuis la proposition → rien envoyé, et `412` côté service ; **deux approbations simultanées du même fichier → une seule écriture, la seconde voit la nouvelle version** ; cellule changée → aucune session ; `403`/`404` → refus ; **`423` (Word ouvert), à l'ouverture de session comme à l'envoi → `Locked`, rien écrit, aucune relecture** ; abandon avant l'envoi → session supprimée, aucun octet ; URL d'envoi non `https` jamais utilisée ; `429` attendu une fois ; historique illisible → écrit, sans numéro ; réponse perdue ou inattendue → tranchée par relecture (`Written`, `NotWritten`, `Unknown`) ; `409` à l'envoi → rien écrit, session supprimée ; numéro de version le plus haut ; `write-check` : version périmée construite, modes acceptés, `--race` n'envoie qu'après avoir vu la version changer. |
| `ApprovalTests`, `OfflineBenchmarkTests` | (ajouts) Un clic venu d'un autre message que la carte d'origine est refusé (`WrongCard`) ; Review n'écrit jamais ; une réaction n'est pas une approbation ; un clic d'un autre fil est refusé. |
| `ProgressTests` | (ajout) Teams refuse la carte comme clôture du plan → plan clos par le résumé, carte publiée une fois dans le fil, clics vérifiés contre elle. |
| `PilotTests`, `TeamsDeliveryTests` | (ajouts) Approbateurs = GUID ; écritures sans approbateur refusées au démarrage ; identifiants nettoyés ; seul `PlanSync-Write` active les écritures. |
| `SdkSurfaceTests`, `ThreadTransportTests` | (ajouts) Carte envoyée comme **une** pièce jointe Adaptive Card avec exactement notre JSON ; réponse au clic : message, statut 200 ; `ForServiceUrl` et `UpdateActivityAsync` ; mise à jour de carte vers le canal et l'adresse de service **du fil**, adresse vérifiée. |

## Ce que couvrent les tests de P7

| Fichier de test | Ce qu'il garantit |
|---|---|
| `ProgressTests` | **Séquence** exacte sur le fil A : départ, trois mises à jour, réponse qui clôt le plan ; versions +1 par changement. **Vrai travail** : au moment de chaque appel, les compteurs (fil, plan, modèle) montrent que l'étape affichée correspond au travail en cours. **Fins** : fil B → arrêt sans message ; plan illisible → erreur ; fil illisible → aucun appel ; sans mention → aucun appel et réponse simple. **Stop** à chacun des cinq moments : rien publié, aucune proposition en attente, plus aucun appel, et le modèle n'est pas appelé si Stop arrive avant la comparaison. **Repli** : départ refusé, indicateur désactivé, mise à jour en échec → une seule réponse qui liste les étapes terminées. Réponse finale en échec → rien republié autrement. Erreur inattendue → l'indicateur est fermé. **SDK** : route du plan liée au canal et au message déclencheur ; traduction des états ; sources refusées sur une étape non terminée ; `PlanConflictException` → Stop. |
| `PilotTests` | (ajout) Le plan de progression est créé **dans le tour**, et seulement pour un message qui sera analysé. |
| `SdkSurfaceTests` | (ajout) Constructeur `Plan(ApiClient, String, String)`, `Context<T>.Api`, `CompleteAsync` → `SendActivityResponse`, `PlanConflictException : HttpRequestException`. |
| `RscReadTests` | (ajout, correctif de la preuve réelle) Une réaction ou un plan attaché par Teams (`etag` et `lastModifiedDateTime` changés, texte identique) n'est **pas** une modification ; une modification ou un autre texte change la révision. |
| `ThreadTransportTests` | (ajout, correctif de la preuve réelle) Chaque ligne d'une réponse devient un paragraphe ; une valeur venue de la conversation ne devient jamais un lien, du HTML ou une formule (ponctuation échappée). |

## Ce que couvrent les tests de P6

| Fichier de test | Ce qu'il garantit |
|---|---|
| `PilotTests` | **Fichier** : 4 requêtes, le jeton Graph **jamais** envoyé à l'URL de téléchargement, contenu servi directement accepté ; 401/403/404/500 → un code et aucun téléchargement ; dossier, PDF, fichier trop gros refusés **avant** le téléchargement ; contenu plus gros qu'annoncé coupé ; fichier enregistré pendant la lecture rejeté ; redirection `http` non suivie ; sans jeton, aucune requête ; attente unique sur 429. **Plan** : valeurs exactes et version du fichier lié ; aucune écriture en P6. **Pilote** (vraie chaîne, faux Graph) : une mention publie les valeurs **actuelles** du fichier sous la racine, en ne demandant que le fichier lié ; sans mention ou dans un autre canal, 0 lecture et 0 requête ; plan refusé → abstention ; aucune différence → rien ; publication en échec signalée. **Démarrage** : configuration prête acceptée, 10 raisons de refus nommées (dont la clé d'API manquante en mode `ApiKey`). **`model-check`** : l'extracteur à règles passe les deux cas ; un modèle muet ou injoignable échoue. **Modèle par clé** : le point de terminaison `/openai/v1/` est dérivé du projet Foundry. |
| `HostSafetyTests`, `TeamsDeliveryTests` | (ajouts) Aucun fichier lié ni confirmation d'audience par défaut ; seul `PlanSync-LiveModel` active le modèle réel. |

## Ce que couvrent les tests de P5

| Fichier de test | Ce qu'il garantit |
|---|---|
| `ThreadTransportTests` | **Adresse** : les sept raisons de refus (autre application, tenant / équipe / canal / racine absents, `conversation.id` complet, adresse de service non `https`), et un refus n'envoie rien. **Transport différé** : canal, racine et adresse de service du **propre** fil ; 32 appels simultanés avec la même clé → une publication ; une clé jamais réutilisée pour un autre fil ; un échec n'est pas réessayé ; un identifiant absent est une erreur. **File par fil** : ordre, un travail à la fois, fils en parallèle, limite d'attente, échec isolé, arrêt propre, 8 fils × 25 travaux sans chevauchement. **Vérification P5** : mention en racine ou en réponse → réponse sous la racine vérifiée par Graph ; deux fils entrelacés avec des adresses de service différentes → aucun mélange, numérotation propre à chaque fil ; hors liste et passif → rien en file, 0 lecture ; réponse introuvable, lecture refusée, adresse refusée. |
| `ArchitectureTests` | (ajout) Aucun dossier ayant accès au SDK Teams n'appelle `SendAsync` ou `SendActivityAsync` (qui pourraient publier au niveau du canal). |
| `HostSafetyTests`, `TeamsDeliveryTests` | (ajouts) Vérification P5 désactivée par défaut, délai de 5 s, 8 travaux en attente au plus par fil ; deux vérifications activées ensemble sont détectées (l'hôte refuse de démarrer) ; seul `PlanSync-ThreadCheck` l'active. |

## Ce que couvrent les tests de P4

| Fichier de test | Ce qu'il garantit |
|---|---|
| `RscReadTests` | Lecture d'une vraie `Activity` JSON (synthétique) : GUID d'équipe, canal, racine du fil, type d'expéditeur, rejets motivés. Lecteur Graph sur un faux serveur : URL exactes, racine puis réponses, pagination dans le budget, `nextLink` vers un autre hôte refusé, statuts → raisons, `Retry-After`, jeton absent, réponses mal formées. Conversion des messages Graph (HTML, expéditeur, révision, suppression). Vérification complète : hors liste et sans mention → **0 requête Graph** ; mention → comptes ; refus → raison. |
| `ContextTests` | (ajout) Tenant et équipe comparés sans tenir compte de la casse, canal exact. |
| `HostSafetyTests`, `TeamsDeliveryTests` | (ajouts) Vérification RSC désactivée et aucune liste autorisée par défaut ; seul `PlanSync-RscCheck` l'active. |
| `SdkSurfaceTests` | (ajout) Le fournisseur de jeton du SDK est bien résolu tel que l'hôte le résout (service à clé `"AzureAd"`). |
| `AppPackageTests` | (ajout) Les règles du manifeste se rejouent aussi sur le manifeste réel téléchargé, via `PLANSYNC_ACTUAL_MANIFEST`. Nouvelle règle : `supportsChannelFeatures` vaut exactement `tier1` (Teams l'exige), jamais l'ancienne `supportedChannelTypes`. |

## Ce que couvrent les tests de P3

| Fichier de test | Ce qu'il garantit |
|---|---|
| `TeamsDeliveryTests` | Déduplication (première livraison / répétition, fenêtre, capacité, 64 appels simultanés) ; sonde : une réponse **uniquement** pour une @mention de cette application, par un humain, dans un canal du bon tenant, une seule fois ; lecture d'une vraie `Activity` JSON (synthétique) ; vérification des identifiants qui ne cite que des **noms de clés** ; seul le profil `PlanSync-Probe` active la sonde et aucun profil n'active écriture, mode passif ou modèle réel. |

## Ce que couvrent les tests de P2

| Fichier de test | Ce qu'il garantit |
|---|---|
| `PlanDocumentTests` | Lecture du tableau Champ \| Valeur ; rejet des cas ambigus (deux tableaux candidats, cellules fusionnées, révisions suivies, clés vides ou dupliquées) ; écriture tout-ou-rien qui ne change **que** les cellules approuvées (diff exact sur le Word synthétique (même contenu que la fixture)) et refuse si la valeur actuelle n'est plus celle attendue. |
| `ContextTests` | Périmètre (tenant / équipe / canal / expéditeur interne), déclencheur (mention ou passif activé), fenêtre d'**un** fil : lecture incomplète, trop de messages, ordre ambigu, racine supprimée → abstention. |
| `DecisionTests` | Contrat d'extraction (empreinte, entrée sans valeurs du plan) ; analyseur : le modèle propose, C# vérifie (champ inconnu, valeur absente des sources, année manquante, conflit, retrait) ; parseur de sortie strict ; extracteur MAF avec un **faux** `IChatClient` ; fabrique Foundry refusée tant que le modèle réel n'est pas activé. |
| `ApprovalTests` | Seul un approbateur nommé peut approuver ; un non-approbateur n'apprend rien de l'état ; 64 clics simultanés → exactement un gagnant ; expiration, remplacement, invalidation. |
| `FlowTests` | Enchaînement complet avec faux : silence par défaut, 0 appel Graph/modèle hors périmètre, une seule proposition par ensemble de changements, relecture avant publication, double vérification à l'approbation, **aucune** réaction ne vaut approbation (API vérifiée par réflexion). |
| `OfflineBenchmarkTests` | Les **27 cas hors ligne** de `benchmark/cases.json` × 5 essais × démarrages (passif, mention seule) = 220 lignes, toutes `PASS`. Garde le registre : ajouter un cas hors ligne sans le câbler fait échouer le test. |

## Ce que couvrent les tests de P1

| Fichier de test | Ce qu'il garantit |
|---|---|
| `SdkSurfaceTests` | Chaque méthode du SDK Teams 2.3.0 que nous utiliserons existe encore avec la bonne signature (plans, réponses en fil, clics de carte, Socket Mode). Une mise à jour qui casse l'API échoue ici, avec un message clair. |
| `HostSafetyTests` | Tout est désactivé par défaut ; le profil HTTPS refuse toute adresse non locale ; aucun identifiant dans les profils de lancement. |
| `ArchitectureTests` | Chaque dossier respecte son namespace, n'utilise aucun autre module et n'utilise que les SDK qui lui sont permis. Le détecteur est lui-même testé sur des exemples. |
| `FixtureIntegrityTests` | Le Word synthétique contient `Beta launch = November 3` et `Pilot regions = 3` ; les cas, le contrat d'extraction et la grille `NOT_RUN` sont cohérents. |
| `AppPackageTests` | Le manifeste de référence respecte les règles du pilote (portée `team`, un seul droit RSC, aucun `.All`). |
| `WorkspaceIsolationTests` | Aucun projet ne référence quoi que ce soit hors de ce workspace ; aucun dépôt imbriqué. |

## Secrets

Aucun secret n'est stocké dans le workspace, dans les profils de lancement ni dans les journaux. Les identifiants du bot sont dans `dotnet user-secrets` (profil utilisateur, hors dépôt) : voir [`docs/adr/0004`](./docs/adr/0004-identities-and-credentials.md). Les clés attendues par l'hôte : `AzureAd:TenantId`, `AzureAd:ClientId`, `AzureAd:ClientCredentials:0:ClientSecret` (et `AzureAd:Instance`, `AzureAd:ClientCredentials:0:SourceType` = `ClientSecret`). Pour la vérification RSC (P4), la liste autorisée : `PlanSync:Binding:TenantId`, `PlanSync:Binding:TeamId` et `PlanSync:Binding:ChannelId` (identifiants, pas des secrets, mais propres au tenant : ils restent hors du dépôt). Pour le pilote (P6), en plus : `PlanSync:Binding:DriveId`, `PlanSync:Binding:ItemId`, `PlanSync:Binding:PlanVisibleToChannelMembers` (votre confirmation d'audience, ADR 0010) et, pour le modèle réel, `PlanSync:Model:ProjectEndpoint` et `PlanSync:Model:Deployment`, plus soit `PlanSync:Model:TenantId` (tenant de la ressource Foundry, pour votre connexion Azure CLI), soit `PlanSync:Model:Authentication=ApiKey` et le secret `Foundry:ApiKey`. Pour l'approbation (P8) : `PlanSync:Binding:ApproverObjectIds:0`, `:1`, … (identifiants d'objet Entra des approbateurs, jamais une adresse ni un nom). Pour les lister sans afficher les valeurs :

```powershell
dotnet user-secrets list --project src/PlanSync.TeamsSdkHost | ForEach-Object { ($_ -split ' = ', 2)[0] }
```
