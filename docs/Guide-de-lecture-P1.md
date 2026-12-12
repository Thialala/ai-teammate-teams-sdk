# Guide de lecture — ce qui a été construit en P1

*Version du 12/12/2026 — structure à **2 projets** (ADR 0001 révisé après le commit initial de P1, `98ec60b`). Ce guide décrit uniquement ce qui existe réellement dans le dépôt.*

## 0. Comment utiliser ce guide

- **Pour comprendre vite** : lisez les sections 1 à 3 (10 minutes).
- **Pour lire le code** : suivez l'ordre de la section 4, puis les sections 5 à 8.
- **Pour vous convaincre que ça marche** : section 10, six expériences sans risque, toutes vérifiées.
- **Un mot ne vous parle pas** : section 11 (glossaire).

Règle de lecture : le code et les commentaires sont en **anglais**, la documentation en **français**.

---

## 1. Où on en est, honnêtement

**P1 = les fondations.** Il n'y a **aucune logique métier** et **aucune connexion à Teams** pour l'instant.

| Existe | N'existe pas encore |
|---|---|
| Une solution .NET (2 projets) qui compile et dont les 49 tests passent | La lecture du fichier Word |
| Le vocabulaire commun (les « types » partagés) | La détection de décisions |
| Un hôte qui démarre en mode « rien ne se connecte » | Le moindre appel à Teams, Graph, Azure ou à un modèle |
| 6 dossiers-modules **vides** (un README chacun) et un test qui garde leurs frontières | Les boutons d'approbation, l'écriture dans Word |
| Les données de recette (cas, Word synthétique, grille) | Le code des handlers de messages |
| 5 décisions d'architecture écrites (`docs/adr/`) | |

Pourquoi commencer ainsi ? Parce que le produit doit **savoir se taire** et ne jamais écrire sans approbation. On a donc d'abord posé les garde-fous et la recette, **avant** d'écrire la moindre fonctionnalité.

---

## 2. Le produit en cinq lignes

PlanSync surveille un fil de discussion d'un canal Teams. Si deux personnes **décident explicitement** quelque chose qui contredit le plan Word (ex. « on décale la bêta au 10 novembre »), il **propose** la modification dans le même fil. Un **approbateur** désigné clique sur *Approve* ; seulement alors, le Word est modifié. Dans tous les cas douteux (question, hypothèse, autre canal…), il **ne dit rien**.

Flux cible (les cases en gras ne sont **pas** encore codées) :

```
Message Teams ──► [Teams] vérifie l'adresse du fil
                      │
                      ▼
              [Context] fenêtre autorisée d'UN seul fil
                      │
                      ▼
          [Decisions] le modèle PROPOSE des candidats ──► C# VÉRIFIE et COMPARE au plan
                      │                                   (lu par [PlanDocument])
                      ▼
          [Approval] mémorise la proposition (en mémoire, jetable)
                      │
                      ▼
          [Teams] carte « Approve / Review » dans le même fil
                      │  clic d'un approbateur vérifié
                      ▼
          [PlanDocument] écrit UNE nouvelle version du Word   ← tout-ou-rien
```

Principe de sécurité central : **le modèle ne fait que proposer des candidats**. Tout le reste (comparaison des valeurs, autorisation, adresse du fil, écriture) est du C# déterministe et testé.

---

## 3. Visite de l'arborescence

```
ai-teammate-teams-sdk/
├─ global.json                  Version du SDK .NET figée
├─ nuget.config                 Source des paquets : nuget.org seulement
├─ Directory.Build.props        Réglages communs à tous les projets
├─ Directory.Packages.props     TOUTES les versions de paquets, à un seul endroit
├─ PlanSync.slnx                La solution (2 projets)
├─ src/
│  └─ PlanSync.TeamsSdkHost/    TOUTE l'application, en un seul projet :
│     ├─ Contracts/             Le vocabulaire commun (types, interfaces)
│     ├─ Teams/ Context/ Decisions/ PlanDocument/ Approval/ Progress/
│     │                         6 modules vides (un README chacun), un dossier + un namespace par module
│     └─ Program.cs, SocketHost.cs, HttpsHost.cs …   L'hôte : démarre l'application
├─ tests/
│  └─ PlanSync.Tests/           Les 49 tests (xUnit)
│     └─ Support/               Générateur du Word synthétique, recherche de la racine du workspace
├─ benchmark/                   Données de recette (immuables)
├─ appPackage/                  Manifeste Teams de RÉFÉRENCE (pas le vrai)
├─ results/                     Résultats mesurés (vide jusqu'à P2)
└─ docs/adr/                    Décisions d'architecture (le « pourquoi »)
```

**Ordre de lecture conseillé :** `README.md` → `src/PlanSync.TeamsSdkHost/Contracts/` → `src/PlanSync.TeamsSdkHost/Program.cs` → `tests/PlanSync.Tests/HostSafetyTests.cs` → `benchmark/cases.json` → `tests/PlanSync.Tests/SdkSurfaceTests.cs` → `tests/PlanSync.Tests/ArchitectureTests.cs` → `docs/adr/`.

> **Pourquoi seulement 2 projets ?** Une première version avait 11 projets (un par module) ; 6 étaient vides. Elle a été remplacée par des dossiers + namespaces, avec un test qui garde les frontières. Raisons, mesures et compromis : `docs/adr/0001-solution-structure.md`.

---

## 4. Le socle .NET (reproductibilité)

Objectif : **« ça compile pareil demain et sur une autre machine »**.

| Fichier | Ce qu'il fait | Ce qui se passe si on le casse |
|---|---|---|
| `global.json` | Impose le SDK .NET 10.0.400 (mises à jour de correctif autorisées seulement). | Un autre SDK est refusé ou signalé. |
| `Directory.Build.props` | S'applique **automatiquement à tous les projets** : `net10.0`, `Nullable` activé, `TreatWarningsAsErrors` (un avertissement = une erreur), fichiers de verrouillage de dépendances. | Les projets divergent de réglages. |
| `Directory.Packages.props` | **Gestion centralisée** : la version de chaque paquet n'est écrite qu'ici. Les `.csproj` écrivent `<PackageReference Include="xunit" />` **sans version**. | Deux versions différentes d'un même paquet pourraient se glisser. |
| `packages.lock.json` (×2) | Photographie exacte (jusqu'aux dépendances indirectes) de ce qui est installé. | `dotnet restore --locked-mode` échoue si ça dérive. |
| `nuget.config` | Une seule source : nuget.org. | |
| `.gitignore` / `.gitattributes` | Exclut `bin/`, `obj/` et tout ce qui est local ; gère les fins de ligne. | |

Le « pourquoi » de chaque version et le statut préversion/stable : `docs/adr/0002-pinned-versions.md`.

---

## 5. `Contracts/` : le vocabulaire commun

Ce dossier (namespace `PlanSync.Contracts`) **n'utilise aucun module ni aucun SDK**. Tous les modules le connaissent. Il ne contient que des **types de données** (des `record`, immuables : une fois créés, on ne les modifie pas) et quelques **interfaces** (des « prises » que les vrais composants brancheront plus tard).

Fil conducteur : l'exemple du plan synthétique (`Beta launch = November 3`, `Pilot regions = 3`).

### 5.1 L'adresse d'un fil — `ThreadAddress.cs`

- **`ThreadKey`** = `AppId + TenantId + TeamId + ChannelId + RootMessageId`. C'est la **clé de tout l'état** (propositions, anti-doublon, sérialisation). Un fil = un message racine (« L1 ») + ses réponses (« L2 »).
- Elle est construite **uniquement** à partir de données d'activité authentifiées, **jamais** depuis un texte de message, un champ de carte ou une sortie de modèle. C'est la défense contre un message qui prétendrait « répondez dans un autre fil ».
- `conversation.id` est **volontairement absent** : il est opaque et on le réutilise tel quel pour répondre, sans l'interpréter.
- **`ThreadAddress`** = la clé + l'`URL de service` régionale authentifiée. Elle sert à répondre **après coup** (réponse différée), hors du tour de parole d'origine.

### 5.2 Le plan — `PlanBinding.cs`

- **`PlanBinding`** : le lien unique canal ↔ fichier Word (tenant, équipe, canal, `DriveId`, `ItemId`) **plus la liste des approbateurs par identifiant d'objet Entra**. Les noms affichés ne servent **jamais** à autoriser.
- **`PlanField`** : une ligne du tableau. Exemple : `Key="beta-launch"`, `Label="Beta launch"`, `RawValue="November 3"`.
- **`PlanDocumentSnapshot`** : ce que le C# sait du document à un instant T (identité, **version**, champs). Le modèle n'en fournit **rien**.

### 5.3 Décisions — `Decisions.cs`

- **`ThreadMessage`** : un message de la fenêtre autorisée. Il porte une `Revision` qui change quand le message est modifié, pour qu'une modification ou suppression puisse **invalider** une proposition.
- **`DecisionStatus`** : `Explicit` (« on décale au 10 novembre »), `Ambiguous` (question, hypothèse, condition → **jamais** suffisant pour proposer), `Withdrawn` (« annulez ce changement »).
- **`DecisionCandidate`** : **ce que le modèle a le droit de renvoyer** : un champ, une valeur proposée, les identifiants des messages sources, un statut. C'est un **candidat**, pas une décision.
  - Exemple : `Field="Beta launch"`, `ProposedValue="November 10"`, `SourceMessageIds=["A0"]`, `Status=Explicit`.
- **`PlanChange`** : un écart **vérifié et calculé en C#** (jamais par le modèle) : `Beta launch : November 3 → November 10`, preuve : message `A0`.

La chaîne est donc : le modèle produit un `DecisionCandidate` → le C# le **vérifie** (les messages existent, la valeur y figure vraiment, le champ est connu) → le C# **compare** au plan → un `PlanChange` apparaît. C'est ce qu'on construira en P2.

### 5.4 Propositions — `ChangeProposal.cs`

- **`ChangeProposal`** : ce qui a été montré au fil, **immuable** : identifiant, adresse du fil, version du Word comparée, révisions des messages-sources, liste de `PlanChange`, date d'expiration. La carte Teams ne transporte qu'un **identifiant opaque** ; les vraies valeurs restent côté serveur (rien de ce qui est cliqué n'est cru sur parole).
- **`ProposalState`** : `Pending → Applying → Applied`, ou `Invalidated` / `Expired`. Seul `Pending` peut passer à `Applying`, et **une seule fois** : c'est le mécanisme anti-double-écriture.

### 5.5 Messages et progression — `Transport.cs`

- **`IThreadReplyTransport`** : « publier une réponse **dans** un fil ». Contrat explicite : en cas de doute sur l'adresse, **refuser** ; ne **jamais** se rabattre sur un nouveau message racine.
- **`IProgressPlan`** : l'indicateur de progression natif de Teams (étapes `Proposed` / `Active` / `Completed`). Il doit toujours se terminer par **exactement un** appel final : `Complete`, `Stop` (rien à proposer : disparaît sans bruit) ou `Fail`.
- Ces interfaces permettront, en P2, de tester la logique avec de **faux** transports, sans Teams.

### 5.6 Les interrupteurs — `PlanSyncOptions.cs`

| Option | Défaut | Effet |
|---|---|---|
| `Transport` | `Disabled` | `Disabled` = aucun réseau ; `Socket` = pilote local ; `Https` = préparé |
| `RequireMention` | `true` | Ne traite que les messages qui mentionnent réellement l'agent |
| `PassiveProcessingEnabled` | `false` | Analyse des messages sans mention |
| `WritesEnabled` | `false` | Toute écriture dans Word. Faux = **proposition seule**, l'approbation est désactivée |
| `LiveModelEnabled` | `false` | Appels réels au modèle Foundry |
| `UxSmokeTestEnabled` | `false` | Test d'interface isolé |

Tous les défauts sont du côté **sûr**. Ces interrupteurs servent aussi de **kill switches** en exploitation.

---

## 6. Les modules (vides pour l'instant)

Chaque module est un **dossier** de `src/PlanSync.TeamsSdkHost/` avec son **namespace** (`PlanSync.Modules.<Nom>`) et un `README.md` (rôle, « ne fait jamais », phase prévue). Il n'y a pas encore de code dedans. Ce que chaque dossier a le droit d'utiliser (règles de `ArchitectureTests`, détaillées dans l'ADR 0001) :

| Dossier | SDK autorisé | Autre module ? |
|---|---|---|
| `Contracts/` | aucun | aucun |
| `Teams/` | SDK Teams | jamais |
| `Progress/` | SDK Teams | jamais |
| `Context/` | aucun | jamais |
| `Decisions/` | Agent Framework, Azure (Foundry) | jamais |
| `PlanDocument/` | Open XML | jamais |
| `Approval/` | aucun | jamais |
| fichiers à la racine (hôte) | SDK Teams, Agent Framework, Azure | tous (c'est lui qui les assemble) |

Les paquets, eux, sont tous déclarés dans le **seul** `PlanSync.TeamsSdkHost.csproj` (regroupés par commentaire : SDK Teams, accès au modèle, accès au Word).

À retenir :

- **Un module n'utilise jamais un autre module** : seul `Contracts` est partagé. Chaque SDK est confiné à ses dossiers.
- Seul **Decisions** connaît le modèle ; il n'a **aucun outil** ni droit d'écriture. Seul **PlanDocument** touche au Word.
- **Ce n'est plus le compilateur qui garantit ces règles, c'est un test** (section 9, `ArchitectureTests`). Conséquence concrète : un `using DocumentFormat.OpenXml;` ajouté dans `Decisions/` **compile sans erreur**, mais fait échouer le test. Voir l'expérience 6.

---

## 7. L'hôte : `PlanSync.TeamsSdkHost`

### 7.1 `Program.cs` : le point d'entrée

1. **Lit une petite configuration de départ** : `appsettings.json`, puis les variables d'environnement, puis la ligne de commande (les suivantes l'emportent).
2. **Convertit** la section `PlanSync` en `PlanSyncOptions`.
3. **Choisit selon `Transport`** :
   - `Disabled` : écrit une ligne de journal, **quitte avec le code 0**. Rien d'autre.
   - `Socket` → `SocketHost.RunAsync(...)`.
   - `Https` → `HttpsHost.RunAsync(...)`.

Pourquoi lire la configuration **avant** de construire l'hôte ? Parce que le **type** d'hôte dépend du mode (hôte générique sans serveur web pour Socket ; ASP.NET Core pour HTTPS).

Astuce de configuration : `PlanSync__Transport=Socket` (deux soulignés `__` = le séparateur `:` des sections .NET).

### 7.2 `SocketHost.cs` : mode développement local

- `Host.CreateApplicationBuilder` (hôte générique, **sans serveur web**, comme l'exige le Socket Mode).
- `AddTeamsBotApplication(teams => { teams.UseSocketMode(); teams.ReplyMode = ReplyMode.Thread; })` : active le Socket Mode et force les réponses **dans le fil**.
- Le processus ouvre des **WebSockets sortants** vers Teams : pas de port entrant, pas de tunnel, pas d'URL publique.
- **Aucun handler de message n'est encore branché** : même connecté, il ne ferait rien.

### 7.3 `SocketLifecycleLogging.cs`

Journalise le cycle de vie des sockets par région : *prête*, *déconnectée*, *reconnectée*. Un arrêt **terminal** (identifiants refusés, Socket Mode non activé pour ce bot) est signalé en erreur. **Jamais** de contenu de message ni de jeton dans les journaux.

### 7.4 `HttpsHost.cs` : préparé, jamais exposé

Même câblage pour la production, mais protégé par `LoopbackOnlyGuard` : il refuse tout démarrage sur une adresse accessible depuis une autre machine (`0.0.0.0`, `http://+:80`, un nom de domaine, une IP du réseau…). Ce garde est testé unitairement (section 9) ; **l'hôte HTTPS complet n'a, lui, jamais été démarré**.

### 7.5 `appsettings.json` et `launchSettings.json`

- `appsettings.json` : tous les interrupteurs en position sûre.
- `launchSettings.json` : 3 profils (`PlanSync-Offline`, `PlanSync-Socket`, `PlanSync-Https`). Aucun identifiant dedans (un test le vérifie). **N'utilisez pas `Socket` ni `Https` avant la phase P3.**

---

## 8. `benchmark/` : la recette écrite avant le code

Ce dossier dit **ce que l'application devra faire**. Les fichiers sont immuables.

| Fichier | Contenu |
|---|---|
| `fixtures/Launch-plan.docx` | Un Word **synthétique** : titre, intro, tableau `Field \| Value` (`Beta launch = November 3`, `Pilot regions = 3`), pied de page. Les paragraphes autour servent à vérifier qu'une écriture ne les abîme pas. |
| `cases.json` | **34 cas** (messages de fils + résultat attendu). |
| `extraction.json` | Le **contrat de modèle** : consignes, température 0, 5 essais par cas, schéma de sortie qui **interdit toute propriété supplémentaire**. `modelPin` est vide tant qu'aucun modèle réel n'a été autorisé. |
| `results.csv` | 74 lignes `NOT_RUN` (un cas × un mode d'exécution). Rien n'est mesuré. |

### Les 34 cas, par couche

| Couche | Nb | Exemples |
|---|---:|---|
| `extraction` | 12 | `A-passive-two-decisions`, `N-question-only`, `N-hypothetical`, `P-malicious-instruction` |
| `extraction+approval` | 2 | `A-cancel-before-approval`, `R-repeated-decision` |
| `policy` | 3 | `P-other-channel`, `P-system-event`, `P-bot-or-guest-sender` |
| `approval` | 6 | `P-unauthorized-click`, `P-reaction-is-not-approval`, `P-cross-thread-click` |
| `document` | 7 | `W-authorized-click-once`, `W-duplicate-delivery`, `W-protected-file` |
| `teams` | 4 | `T-stop-during-steps`, `T-restart-pending-card` |

### Lire un cas : `A-passive-two-decisions`

- Message `A0` (Alex) : « We need to move the beta launch to November 10. The pilot will also be limited to two regions. »
- Message `A1` (Sam) : « Agreed. Let's update the plan before the team sync. »
- **Attendu si le mode passif est actif** : `proposal` avec 2 changements — `Beta launch : November 3 → November 10` et `Pilot regions : 3 → 2` (« two regions » doit être normalisé en `2` par le C#), preuves : `A0`.
- **Attendu si l'agent ne répond qu'aux mentions et que personne ne l'a mentionné** : `silent`.

Les résultats attendus utilisent un vocabulaire fermé : `proposal`, `silent`, `abstain`, `invalidate`, `no_write`, `refuse`.

### Modes d'exécution

`offline` (sans cloud) · `live-model` (vrai modèle, uniquement avec autorisation) · `teams-proposal-only` · `teams-write`. Statuts : `PASS`, `DEGRADED`, `FAIL`, `BLOCKED`, `NOT_RUN`.

---

## 9. Les tests (49)

### 9.1 Mode d'emploi xUnit

- `[Fact]` : un test, une exécution.
- `[Theory]` + `[InlineData(...)]` : le **même test** rejoué pour chaque jeu de données.
- Ici : **31 méthodes** → **49 exécutions**, car 4 théories se déploient (3 + 5 + 9 + 5 jeux).
- Un test échoue dès qu'un `Assert` n'est pas vrai ; le message dit *attendu* / *obtenu*.

### 9.2 Que vérifie chaque fichier

**`HostSafetyTests` — 11 exécutions : « tout est coupé par défaut »**

| Test | Vérifie |
|---|---|
| `Defaults_open_no_connection_and_enable_nothing` | `new PlanSyncOptions()` est entièrement sûr (code C#). |
| `Shipped_appsettings_keep_every_default_safe` | Idem pour le fichier `appsettings.json` réel. |
| `Https_profile_accepts_loopback_addresses` (×3) | `localhost`, `127.0.0.1`, `[::1]` sont acceptés. |
| `Https_profile_refuses_any_address_reachable_from_elsewhere` (×5) | `0.0.0.0`, `+`, `*`, un domaine, une IP LAN sont **refusés**. |
| `Launch_profiles_never_contain_credentials` | Aucun `ClientSecret` / `AzureAd__` dans les profils de lancement. |

**`SdkSurfaceTests` — 9 : « le SDK Teams 2.3.0 est bien celui qu'on croit »**

Ces tests utilisent la **réflexion** : ils inspectent la bibliothèque installée et vérifient que **chaque méthode que PlanSync appellera plus tard existe encore avec la bonne signature** : plan de progression (démarrer, mettre à jour, arrêter, terminer), réponse en mode fil, réponse différée par canal/racine/URL, identité du fil (`Channel.Id`, `ReplyChain.Id`, `Tenant.Id`, `Team.AadGroupId`), filtre des mentions, gestionnaire d'actions de carte, mise à jour d'une carte partagée, Socket Mode. Ils vérifient aussi que le plan et le Socket Mode sont **toujours marqués expérimentaux**.
Intérêt : si une mise à jour du SDK casse l'API, vous le savez **immédiatement et au même endroit**, pas au milieu d'une phase ultérieure. Limite : ils prouvent que l'API **existe**, pas qu'elle **fonctionne** dans votre tenant.

**`ArchitectureTests` — 16 : « chaque dossier reste à sa place »**

Comme il n'y a plus qu'un projet, le compilateur ne protège plus les frontières entre modules. Ce fichier le fait : il lit le code source de chaque dossier (commentaires ignorés) et vérifie trois choses.

1. Le **namespace** correspond au dossier (sinon les contrôles suivants pourraient être contournés).
2. Un module n'utilise **jamais un autre module ni l'hôte** ; `Contracts` n'utilise aucun module.
3. Chaque **SDK** n'apparaît que dans ses dossiers (tableau de la section 6).

| Test | Exécutions | Vérifie |
|---|---:|---|
| `Every_source_file_respects_the_rules_of_its_folder` | 1 | Tous les vrais `.cs` du projet. Garde anti-test-vide : il doit voir `Contracts/` et l'hôte. |
| `Every_module_folder_exists_and_explains_its_role` | 1 | Les 6 dossiers existent et ont un `README.md`. |
| `Detector_flags_forbidden_dependencies` | 9 | Le détecteur **attrape** des violations synthétiques : `Decisions` → `PlanDocument`, `Decisions` → Open XML, `Contracts` → SDK Teams, `Context` → Azure, `Teams` → Agent Framework, mauvais namespace, `Progress` → hôte, `PlanDocument` → SDK Teams, hôte → Open XML. |
| `Detector_accepts_allowed_dependencies` | 5 | Le détecteur **laisse passer** les usages permis (dont un `using` mis en commentaire). |

Limite : c'est un scan de **texte**, moins strict qu'un compilateur (réflexion ou noms construits dynamiquement passent). Il sert à attraper les erreurs honnêtes, pas le sabotage.

**`FixtureIntegrityTests` — 6 : « la recette est cohérente »**

- Le Word contient exactement `Field|Value`, `Beta launch|November 3`, `Pilot regions|3`.
- Le générateur produit un Word lisible avec le titre et le pied de page.
- `cases.json` est bien formé : identifiants uniques, auteurs et canaux connus, modes et résultats valides, **chaque preuve citée est un message du même cas**.
- Les valeurs de départ de `cases.json` = celles du Word.
- Le contrat d'extraction interdit les propriétés en trop et impose les 4 champs.
- La grille de résultats est **entièrement `NOT_RUN`** et couvre exactement chaque cas × chaque mode.

**`AppPackageTests` — 5 : « le manifeste Teams respecte les règles du pilote »**

Installation limitée à `team` ; un seul droit RSC (`ChannelMessage.Read.Group`, type Application) ; aucun droit `.All`, `.Send.`, `Member.` ni `copilotAgents` ; l'identité Entra = l'identifiant du bot ; nom « PlanSync Ignite » + version valide. Ces tests s'exécutent sur le manifeste de **référence** ; en P4 ils s'appliqueront au manifeste **réel** téléchargé.

**`WorkspaceIsolationTests` — 2 : « ce dossier est autonome »**

Aucune référence de projet vers l'extérieur ; aucun dépôt git imbriqué.

### 9.3 Les outils de test (dossier `tests/PlanSync.Tests/Support/`)

- **`WorkspaceRoot`** : remonte l'arborescence jusqu'à `global.json` pour retrouver la racine, d'où que le test s'exécute.
- **`LaunchPlanDocxBuilder`** : fabrique le Word synthétique avec Open XML (titre en gras, intro, tableau à bordures, pied de page). Il a produit `benchmark/fixtures/Launch-plan.docx` une fois pour toutes ; il servira aussi à fabriquer les **variantes** des tests de P2 et suivantes (document modifié à la main, etc.).

---

## 10. Six expériences à faire vous-même

Toutes lancées avec succès pendant la rédaction. Depuis la racine du dépôt, dans PowerShell.

**1. Tout tester**
```powershell
dotnet test PlanSync.slnx
```
Attendu : `Réussi!  - échec : 0, réussite : 49, ignorée(s) : 0, total : 49`.

**2. Ne lancer qu'une famille de tests**
```powershell
dotnet test PlanSync.slnx --filter "FullyQualifiedName~HostSafetyTests"
```
Attendu : 11 réussis. Pour **lister** les tests : `dotnet test PlanSync.slnx --no-build --list-tests`.

**3. Lancer l'hôte (mode sûr, aucun réseau)**
```powershell
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Offline
```
Sortie réelle (code retour 0) :
```
info: PlanSync[0]
      PlanSync started with Transport=Disabled: no network connection is opened. Set PlanSync__Transport=Socket (local pilot) or Https once the matching phase is approved.
```

**4. Casser un garde-fou pour voir un test l'attraper**
Dans `src/PlanSync.TeamsSdkHost/Contracts/PlanSyncOptions.cs`, remplacez
`public bool WritesEnabled { get; set; }` par `public bool WritesEnabled { get; set; } = true;`, puis :
```powershell
dotnet test PlanSync.slnx --filter "FullyQualifiedName~HostSafetyTests"
```
Résultat observé : **1 échec** (`Defaults_open_no_connection_and_enable_nothing`, `Expected: False / Actual: True`), 10 réussites.
Remarquez que `Shipped_appsettings_keep_every_default_safe` **passe encore** : `appsettings.json` écrit explicitement `false`. Il y a donc **deux couches** de protection, et chacune a son propre test. Annulez ensuite :
```powershell
git checkout -- src/PlanSync.TeamsSdkHost/Contracts/PlanSyncOptions.cs
```

**5. Regarder l'historique et le Word de test**
```powershell
git --no-pager log --stat -1
Invoke-Item benchmark\fixtures\Launch-plan.docx   # ouvrez en lecture, n'enregistrez rien
```

**6. Violer une frontière entre modules**
Créez le fichier `src/PlanSync.TeamsSdkHost/Decisions/Probe.cs` :
```csharp
using DocumentFormat.OpenXml.Packaging;

namespace PlanSync.Modules.Decisions;

internal static class Probe
{
    public static Type Leak() => typeof(WordprocessingDocument);
}
```
Puis :
```powershell
dotnet test PlanSync.slnx --filter "FullyQualifiedName~ArchitectureTests"
```
Résultat observé : **le code compile** (un seul projet voit tous les paquets), mais **1 échec** : `Collection: ["Decisions\\Probe.cs: must not use the Open XML"]`. Supprimez ensuite `Probe.cs` : les 49 tests repassent au vert. C'est exactement la garantie que le compilateur offrait avec 11 projets, désormais assurée par le test.

> ⛔ Ne lancez **pas** les profils `PlanSync-Socket` / `PlanSync-Https` : aucun identifiant n'est configuré et ces phases ne sont pas encore approuvées.

---

## 11. Glossaire

| Terme | Signification |
|---|---|
| **Fil / thread** | Un message racine et toutes ses réponses dans un canal. |
| **L1 / L2** | L1 = message racine ; L2 = réponse dans le fil. Toutes les réponses de PlanSync sont en L2. |
| **Candidat vs décision** | Le modèle renvoie un *candidat* (suggestion). Seul le C# vérifié peut en faire un *changement* proposé. |
| **Mode passif / mention seule** | Passif : l'agent analyse les messages même sans mention. Mention seule : il ne traite que ceux qui le mentionnent. |
| **RSC** | *Resource-Specific Consent* : droit accordé à l'application sur **une** équipe (ici : lire les messages du canal), au lieu d'un droit global. |
| **Socket Mode** | Teams livre les messages via des WebSockets ouverts **par votre processus** : pratique en local, sans URL publique. Préversion. |
| **Microsoft Graph** | L'API Microsoft pour lire les messages d'un fil et accéder au fichier Word. |
| **MAF / Foundry** | Microsoft Agent Framework (appel du modèle) / Azure AI Foundry (hébergement du modèle). |
| **Open XML** | Le format interne d'un `.docx` ; la bibliothèque `DocumentFormat.OpenXml` le lit sans avoir besoin de Word. |
| **Kill switch** | Interrupteur qui coupe une fonction en exploitation (ex. `WritesEnabled`). |
| **Loopback** | Adresse locale de la machine (`127.0.0.1`, `localhost`, `::1`), inaccessible depuis le réseau. |
| **Record / `ImmutableArray`** | Un `record` est un type de donnée immuable. Un `ImmutableArray` n'est pas comparé par contenu avec `==` ; c'est pourquoi les futurs tests compareront des projections (des listes de valeurs simples). |
| **Fichier de verrouillage (lock file)** | Liste exacte des versions installées, pour un build reproductible. |
| **ADR** | *Architecture Decision Record* : une décision, son contexte et ses conséquences (`docs/adr/`). |
| **eTag / version** | Empreinte de la version d'un fichier, pour détecter qu'il a changé depuis la proposition. |

---

## 12. Ce que P1 ne prouve pas

- **Rien côté Teams, Graph ou Azure** : aucune connexion, aucun consentement, aucun modèle appelé.
- **L'écriture dans Word reste un pari** : la documentation Graph ne liste pas `Files.SelectedOperations.Selected` pour l'opération d'écriture (ADR 0005). Si le test réel échoue, le résultat sera « proposition seule » et sera annoncé comme tel.
- Les tests du SDK prouvent que les **signatures** existent, pas le **comportement**.
- Les hôtes Socket et HTTPS **n'ont jamais été démarrés**.
- Les **attentes** de `cases.json` n'ont encore été confrontées à aucune implémentation : c'est le rôle de P2.
- La garantie de frontières entre modules repose sur un **scan de texte** (`ArchitectureTests`), pas sur le compilateur : elle attrape les erreurs honnêtes, pas le contournement délibéré (voir ADR 0001).

---

## 13. La suite (non démarrée, sur votre accord)

**P2 — cœur métier hors ligne**, sans cloud ni modèle réel : lecture du tableau Word, normalisation (« two regions » → 2), comparaison en C#, politique de périmètre et de mentions, mémoire des propositions, extracteur déterministe de test. Critère de sortie : sur la fixture, **exactement les 2 écarts attendus**, **0** sur les cas négatifs, **5 exécutions sur 5** identiques. Les 12 cas `extraction` et les 3 cas `policy` de `benchmark/cases.json` deviennent alors des tests exécutables.

Pour retrouver le raisonnement derrière chaque choix : `docs/adr/0001` à `0005`.
