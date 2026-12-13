# ADR 0010 — Accès au fichier du plan et proposition sur mention (P6)

**Statut :** accepté. **Prouvé hors ligne** (382 tests) **et sur le tenant le 13/12/2026** : droit `read` sur le seul fichier, refus du fichier voisin, proposition dans un vrai fil avec l'extracteur à règles puis avec le modèle réel. Voir « Preuve réelle ».

## Contexte
Critère de P6 (guide, tableau des phases) : *accès `read` au seul fichier ; proposition en texte quand on mentionne l'agent. Gate : valeurs actuelles exactes ; refus sur un autre fichier ; rien sans mention.*

Le guide (§5, « Accès au fichier ») décrit trois étapes en mode applicatif avec `Files.SelectedOperations.Selected` :
1. consentement administrateur de la permission (seul, il ne donne accès à rien) ;
2. attribution d'un rôle **sur le fichier** (`read` en P6, `write` en P8). L'attribution **rompt l'héritage** des permissions de ce fichier ;
3. jeton application, et refus attendu sur un autre fichier du même dossier.

Le guide (§4, vérification 3) exige aussi que les valeurs du plan affichées soient **visibles de l'audience du fil**, et précise : *un succès Graph applicatif n'en est pas la preuve*.

Jusqu'en P5, `ThreadDecisionFlow` n'était piloté que par des tests. P6 le branche sur Teams.

## Décisions

1. **Lecture du fichier : `GraphFileReader` (module Graph, `HttpClient` seulement).** Quatre requêtes, jamais de liste de dossier ni de recherche (l'identifiant du fichier vient de la configuration) :

   | # | Requête | Pourquoi |
   |---|---|---|
   | 1 | `GET drives/{d}/items/{i}?$select=id,eTag,size,file` | Est-ce un `.docx` (type MIME exact) ? Moins de 5 Mo ? Quelle version (`eTag`) ? Un dossier, un PDF ou un fichier trop gros est refusé **avant** tout téléchargement. |
   | 2 | `GET drives/{d}/items/{i}/content` | Graph répond 302 vers une URL pré-authentifiée (ou 200 avec le contenu). |
   | 3 | `GET` de cette URL | Les octets, lus avec une limite de 5 Mo, que la taille soit annoncée ou non. **Le jeton Graph n'y est pas envoyé**, et seule une URL `https` est suivie. |
   | 4 | `GET drives/{d}/items/{i}?$select=eTag` | Le fichier a-t-il été enregistré pendant le téléchargement ? Si oui, les octets ne sont pas utilisés (`ChangedWhileReading`). |

   - Le `HttpClient` ne suit **aucune** redirection tout seul (`AllowAutoRedirect = false`). C'est le code qui suit la redirection, sans le jeton. On peut ainsi **prouver** que le jeton ne quitte pas Graph : un test échoue si on l'envoie à l'URL de téléchargement (essai de mutation fait).
   - Chaque échec devient un code (`PlanDocumentProblem`), jamais un octet du fichier :

     | Code | Cause |
     |---|---|
     | `AccessDenied` | 401 ou 403 : pas de droit sur ce fichier |
     | `NotFound` | 404 |
     | `Unavailable` | 429 ou 503 trop longs, erreur réseau, réponse inattendue, pas de jeton |
     | `ChangedWhileReading` | le fichier a changé pendant le téléchargement |
     | `NotAPlanFile` | dossier, autre type de fichier, trop gros |

   - Le flux transforme chacun de ces codes en abstention (`PlanNotReadable`) : **rien** n'est publié.
   - Une seule attente si Graph demande de ralentir (`Retry-After` court), comme pour la lecture du fil.

2. **Version du plan = `eTag`.** C'est elle qu'utilise la clé d'une proposition. En P8, elle servira de garde côté service (`If-Match`) pour l'écriture.

3. **`GraphPlanDocumentStore` (hôte) joint Graph et Open XML.** Les deux modules ne se connaissent pas (règle d'architecture), donc la classe qui les relie vit à la racine de l'hôte. Lecture = `GraphFileReader` puis `PlanTableReader` (aucun modèle ne lit le plan). En P6, l'écriture répond toujours `Refused` sans aucune requête : l'application n'a qu'un droit `read`.

4. **Vérification d'audience = attestation de l'opérateur.** L'application **ne peut pas** la vérifier seule avec les droits autorisés :
   - savoir si le fichier est dans le dossier « Fichiers » du canal pilote demanderait `ChannelSettings.Read.Group` (RSC) ; le prompt n'autorise que `ChannelMessage.Read.Group` ;
   - lire les permissions du fichier ou de la bibliothèque demanderait des droits plus larges que le droit `read` sur un seul fichier ;
   - et, comme le dit le guide, un succès Graph applicatif ne prouve pas ce qu'un **membre** du canal peut voir.

   Donc :
   - le réglage `PlanSync:Binding:PlanVisibleToChannelMembers` (faux par défaut) est la confirmation, par vous, que **tous les membres du canal pilote peuvent déjà ouvrir le plan**. Le plus simple : le fichier est dans le dossier « Fichiers » du canal pilote, avec les permissions de l'équipe ;
   - sans cette confirmation, le pilote **refuse de démarrer** ;
   - l'attribution du droit `read` à l'application rompt l'héritage : le fichier garde une **copie** des permissions de son dossier, plus celle de l'application. Si les permissions du dossier changent plus tard, celles du fichier ne suivent plus. Il faut alors refaire la vérification et la confirmation (guide §4 : « après changement d'audience, suspendre les propositions jusqu'à revalidation »).
   - Les messages cités, eux, sont dans le même fil : leur audience est celle du fil.

5. **Le pilote = le vrai `ThreadDecisionFlow`**, branché quand **aucune** vérification de diagnostic n'est activée (profils `PlanSync-Socket` et `PlanSync-LiveModel`).

   | Étape | Où | Si le message échoue |
   |---|---|---|
   | 1. Liste autorisée (`ScopePolicy`) | dans le tour | compté `outOfScope.<raison>` ; rien n'est lu |
   | 2. Déclencheur (`TriggerPolicy`) : mention seulement | dans le tour | compté `notTriggered` ; rien n'est lu |
   | 3. Mise en file pour **ce** fil (`ThreadWorkQueue`) | dans le tour | `triggered.Dropped` si la file du fil est pleine |
   | 4. `ThreadDecisionFlow` : fil → plan → extraction → vérification → décision → relecture du fil → publication | en arrière-plan | abstention ou silence, **rien** n'est publié |

   - Les étapes 1 et 2 sont faites **dans le tour**, avant la mise en file : un message qui ne sera pas traité ne coûte ni lecture Graph ni travail de fond. Le flux les refait (elles ne coûtent rien) pour rester sûr s'il est appelé autrement.
   - Publication : du **texte** (pas encore de carte), par le transport différé de P5, sous la racine du fil, avec l'identifiant de proposition comme clé d'idempotence :
     > I found two differences between this discussion and the launch plan.
     > Beta launch: November 3 → November 10
     > Pilot regions: 3 → 2
   - Sans différence, en cas d'abstention ou de conflit : **aucun message visible** (règle de la recette).
   - Si la publication échoue, la proposition est rendue inutilisable (elle ne pourra jamais être approuvée en P8) et l'échec est journalisé par son type.
   - Propositions en mémoire, une seule instance (ADR 0003) : un redémarrage les oublie. C'est sans conséquence en P6, car rien ne peut encore être approuvé.

6. **Le pilote refuse de démarrer (code 3) plutôt que de tourner à moitié configuré** (`PilotSetup.Problems`, fonction pure testée). Les problèmes sont journalisés par **nom de réglage**, jamais par valeur :
   - liaison incomplète (tenant, équipe, canal, drive, fichier) ou tenant différent de celui du bot ;
   - audience non confirmée (`PlanVisibleToChannelMembers`) ;
   - mode passif (`PassiveProcessingEnabled`, ou `RequireMention=false`) : c'est P9 ;
   - écritures activées (`WritesEnabled`) : c'est P8 ;
   - test UX activé (`UxSmokeTestEnabled`) ;
   - modèle réel demandé sans point de terminaison `https` ou sans nom de déploiement ;
   - authentification par clé demandée (`PlanSync:Model:Authentication=ApiKey`) sans clé `Foundry:ApiKey`.

7. **Extracteur : le modèle réel seulement sur demande explicite.**
   - Profil `PlanSync-LiveModel` (`LiveModelEnabled=true`) : `MafDecisionExtractor` sur le déploiement Foundry. Une mention analysée = un appel au modèle.
   - Profil `PlanSync-Socket` : l'extracteur **à règles**, annoncé dans le journal par un avertissement (« OFFLINE RULES, not a model »). Il permet de prouver la chaîne Teams → Graph → Word → proposition **sans coût de modèle**. Une proposition obtenue ainsi ne dit **rien** de la qualité d'extraction.
   - Seul le profil `PlanSync-LiveModel` active le modèle réel (`TeamsDeliveryTests`).
   - **Deux façons de s'authentifier auprès du modèle** (`PlanSync:Model:Authentication`). Les deux mènent au **même** `MafDecisionExtractor`, donc au même contrat d'extraction (température 0, 600 jetons au plus) et à la même vérification en C# :

     | Mode | Client | Point de terminaison | Secret |
     |---|---|---|---|
     | `AzureCli` (défaut) | `AIProjectClient` + `AzureCliCredential` (tenant de la ressource : `PlanSync:Model:TenantId`) | le point de terminaison du **projet** Foundry | aucun : votre connexion `az` |
     | `ApiKey` | `OpenAI.Chat.ChatClient` + `ApiKeyCredential`, puis `AsIChatClient()` | `https://<hôte>/openai/v1/`, dérivé du point de terminaison du projet (`FoundryAgentFactory.OpenAIEndpoint`) | `Foundry:ApiKey` dans user-secrets |

   - **Pourquoi la clé pour la preuve réelle (votre choix).** La ressource Foundry est dans un **autre** tenant que celui de Teams. Le jeton Azure CLI pour ce tenant exigeait une authentification multifacteur (`AADSTS50076`) que l'hôte, non interactif, ne peut pas fournir. Le point de terminaison du projet n'accepte qu'Entra ID ; le point de terminaison compatible OpenAI (`/openai/v1/`) accepte la clé. Le mode `AzureCli` reste le défaut et le chemin recommandé hors démonstration (pas de secret à faire tourner).
   - Les paquets `OpenAI` et `Microsoft.Extensions.AI.OpenAI` étaient déjà là (dépendances de Microsoft Agent Framework) ; ils sont désormais **référencés directement et épinglés** aux mêmes versions (ADR 0002). `ArchitectureTests` les confine aux modules Decisions et à l'hôte, comme les autres SDK d'IA.

8. **Modèle de la preuve réelle : le déploiement `gpt-4.1` (version 2025-04-14).** Le contrat d'extraction gelé fixe une température de 0, un `topP` de 1 et 600 jetons de sortie au plus. Un modèle de raisonnement refuserait ces réglages ou consommerait ces 600 jetons à réfléchir avant de répondre (non essayé : `gpt-4.1` a été choisi d'emblée). `benchmark/extraction.json` étant immuable, l'épinglage du modèle est noté ici plutôt que dans son champ `modelPin`.

9. **Deux commandes d'opérateur**, sur le modèle de `graph-check` (codes et comptes, jamais de contenu) :
   - `plan-check` lit le fichier lié et affiche `outcome=read fields=N` (code 0). `plan-check --item <id>` demande un **autre** fichier du **même** drive (la commande ne peut pas viser une autre bibliothèque) : refus attendu (`AccessDenied` ou `NotFound`, code 5).
   - `model-check` (profil `PlanSync-LiveModel` obligatoire) : deux appels au modèle réel sur deux fils **synthétiques** de la recette (A : deux décisions → deux changements attendus ; B : une question et un terme privé → aucun). Il passe par **exactement** la requête du pilote (`ThreadAnalysisStep.BuildRequest`) et la même vérification (`DecisionAnalyzer`). Il affiche les changements trouvés, les jetons consommés et la latence ; code 6 si un cas échoue. Un test prouve que l'extracteur à règles passe les deux cas : un échec en réel désigne donc le modèle, pas la commande.

## Ce que P6 ne couvre pas encore
- **Carte, bouton Approve, écriture** : P8. Le texte de la proposition est celui que portera la carte.
- **Étapes de progression** : P7.
- **Mode passif** et coalescence : P9.
- **Test UX Ignite (« P5b »)** : il demande un appel réel au modèle (résumé) et des cartes collaboratives. Proposé comme **P6b**, après la preuve réelle de P6, car la mécanique des cartes sert ensuite à P8.

## Questions ouvertes, tranchées par la preuve réelle
- **`Files.SelectedOperations.Selected` permet-il `GET …/content` ? Oui.** La documentation de cette opération ne listait que `Files.Read.All` et au-dessus ; avec le seul rôle `read` sur le fichier, `plan-check` a lu le contenu (`outcome=read fields=2`).
- **Le fichier voisin répond-il 403 ou 404 ? 404 (`NotFound`).** Pour l'application, le fichier voisin n'existe pas : elle ne peut même pas savoir qu'il est là.
- **Le Socket Mode reçoit-il encore les messages après une reconnexion ? Oui : la réserve d'ADR 0009 est levée.** Pendant le pilote, les trois régions se sont reconnectées d'elles-mêmes (`Region emea ready.`, `Region amer ready.`, `Region apac ready.`) ; la mention suivante a été reçue et traitée (`Started`, puis `Silent (NoDifference)`).

## Preuve réelle (faite le 13/12/2026, étape par étape, sur votre accord)

| # | Étape | Résultat |
|---|---|---|
| 1 | Word synthétique (`benchmark/fixtures/Launch-plan.docx`) et une copie voisine (`Launch-plan-copy.docx`) déposés par vous dans le dossier « Fichiers » du canal pilote | ✅ l'historique des versions s'ouvre (retour arrière humain d'une écriture en P8, ADR 0005) |
| 2 | Permission application `Files.SelectedOperations.Selected` déclarée sur l'inscription du bot, puis consentement | ✅ **mais** `az ad app permission admin-consent` a répondu sans erreur **sans** créer l'attribution. Elle a été faite de façon ciblée : `POST /servicePrincipals/{Graph}/appRoleAssignedTo` (ce seul rôle, pour ce seul principal de service), puis relue |
| 3 | Rôle `read` attribué à l'application sur **le seul** fichier du plan : `POST /drives/{d}/items/{plan}/permissions` avec `{"grantedToV2":{"application":{"id":…}},"roles":["read"]}` | ✅ fait par **vous**, dans votre terminal, avec Microsoft Graph PowerShell (permission déléguée `Files.ReadWrite.All`) : la connexion interactive (WAM) est impossible depuis le terminal non interactif de l'agent. Le script exigeait exactement un fichier de chaque nom. Après coup : permissions de l'équipe recopiées sur le fichier (héritage rompu) + `read` pour l'application ; la copie voisine n'a **aucune** permission d'application |
| 4 | user-secrets : `PlanSync:Binding:DriveId`, `PlanSync:Binding:ItemId`, `PlanSync:Binding:PlanVisibleToChannelMembers=true` | ✅ |
| 5 | `plan-check`, puis `plan-check --item <copie voisine>` | ✅ `plan-check: outcome=read fields=2 version=present graphRequests=4` (code 0), puis `plan-check: outcome=not-read problem=NotFound graphRequests=1` (code 5) |
| 6 | `model-check` sur `gpt-4.1` (mode `ApiKey`) | ✅ cas A : `Beta launch: November 3 -> November 10; Pilot regions: 3 -> 2`, 699 + 60 jetons, 2,8 s ; cas B : aucun changement, 684 + 5 jetons, 1,5 s |
| 7 | Pilote `PlanSync-Socket` (règles), puis `PlanSync-LiveModel` (`gpt-4.1`) | ✅ voir ci-dessous |

Pilote, messages de la recette postés par vous dans de vrais fils (journal de l'hôte, étiquettes de fil anonymisées par `ThreadTags`) :

| Extracteur | Fil | Ce que Teams a montré | Journal |
|---|---|---|---|
| règles | A : deux messages sans mention | rien | `NotTriggered (InScope)` × 2 |
| règles | A : mention | « I found two differences… », `Beta launch: November 3 → November 10`, `Pilot regions: 3 → 2` | `Thread ce4d2b: Proposal (Proposed), changes=2, 7.1 s` |
| règles | B : SILEX, « What if… five regions? », mention | rien | `Thread 5300fc: Silent (NoDifference), changes=0, 2.3 s` |
| règles | mention dans un autre canal | rien | `OutOfScope (WrongChannel)` |
| règles | B : nouvelle mention **après la reconnexion** des trois régions | rien | `Thread 5300fc: Silent (NoDifference), changes=0, 2.5 s` |
| `gpt-4.1` | A2 (nouveau fil, mêmes messages) : mention | les deux mêmes différences | `Thread f73860: Proposal (Proposed), changes=2, 10.3 s` |
| `gpt-4.1` | B2 (nouveau fil, mêmes messages) : mention | rien | `Thread 61691a: Silent (NoDifference), changes=0, 3.5 s` |

**Observation, sans conclusion.** Dans A2, l'hôte n'a journalisé qu'un `NotTriggered` avant la mention au lieu de deux (B2 en a bien eu deux). Le résultat n'en dépend pas : à la mention, le fil entier est relu par Graph, pas reconstitué à partir des Activities reçues. À surveiller ; si cela se reproduit, ce sera pertinent pour le mode passif (P9), qui, lui, réagira aux messages reçus.

**L'hôte émet aussi un avertissement du SDK au démarrage** (`BotTokenProvider` : « There's no credential for file downloads… client secret… »). Il concerne les téléchargements de pièces jointes **par le SDK Teams** via SharePoint, pas la lecture du plan par Graph, qui fonctionne (étape 5).

Retour arrière (identifiants dans les notes de l'opérateur, jamais dans le dépôt) :
- droit sur le fichier : `DELETE /drives/{d}/items/{plan}/permissions/{id}` (délégué `Files.ReadWrite.All`) ;
- permission de l'application : `DELETE /servicePrincipals/{bot}/appRoleAssignments/{id}`, puis retrait de `requiredResourceAccess` ;
- réglages : `dotnet user-secrets remove` des clés de l'étape 4 et du modèle.
