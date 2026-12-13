# ADR 0010 — Accès au fichier du plan et proposition sur mention (P6)

**Statut :** accepté. **Prouvé hors ligne** (378 tests). La preuve sur le tenant (droit `read` sur le seul fichier, proposition dans un vrai fil) attend votre accord : voir « Preuve réelle prévue ».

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
   - modèle réel demandé sans point de terminaison `https` ou sans nom de déploiement.

7. **Extracteur : le modèle réel seulement sur demande explicite.**
   - Profil `PlanSync-LiveModel` (`LiveModelEnabled=true`) : `MafDecisionExtractor` sur le déploiement Foundry, avec votre connexion Azure CLI (`AzureCliCredential`), **aucune clé**. Une mention analysée = un appel au modèle.
   - Profil `PlanSync-Socket` : l'extracteur **à règles**, annoncé dans le journal par un avertissement (« OFFLINE RULES, not a model »). Il permet de prouver la chaîne Teams → Graph → Word → proposition **sans coût de modèle**. Une proposition obtenue ainsi ne dit **rien** de la qualité d'extraction.
   - Seul le profil `PlanSync-LiveModel` active le modèle réel (`TeamsDeliveryTests`).

8. **Deux commandes d'opérateur**, sur le modèle de `graph-check` (codes et comptes, jamais de contenu) :
   - `plan-check` lit le fichier lié et affiche `outcome=read fields=N` (code 0). `plan-check --item <id>` demande un **autre** fichier du **même** drive (la commande ne peut pas viser une autre bibliothèque) : refus attendu (`AccessDenied` ou `NotFound`, code 5).
   - `model-check` (profil `PlanSync-LiveModel` obligatoire) : deux appels au modèle réel sur deux fils **synthétiques** de la recette (A : deux décisions → deux changements attendus ; B : une question et un terme privé → aucun). Il passe par **exactement** la requête du pilote (`ThreadAnalysisStep.BuildRequest`) et la même vérification (`DecisionAnalyzer`). Il affiche les changements trouvés, les jetons consommés et la latence ; code 6 si un cas échoue. Un test prouve que l'extracteur à règles passe les deux cas : un échec en réel désigne donc le modèle, pas la commande.

## Ce que P6 ne couvre pas encore
- **Carte, bouton Approve, écriture** : P8. Le texte de la proposition est celui que portera la carte.
- **Étapes de progression** : P7.
- **Mode passif** et coalescence : P9.
- **Test UX Ignite (« P5b »)** : il demande un appel réel au modèle (résumé) et des cartes collaboratives. Proposé comme **P6b**, après la preuve réelle de P6, car la mécanique des cartes sert ensuite à P8.

## Questions ouvertes, tranchées par la preuve réelle
- `Files.SelectedOperations.Selected` permet-il `GET …/content` ? La documentation de cette opération ne liste que `Files.Read.All` et au-dessus ; la page « selected permissions » dit qu'un rôle sur un fichier se comporte comme la permission équivalente limitée à ce fichier. Plausible, **non prouvé** : `plan-check` le dira.
- Le fichier voisin répond-il 403 ou 404 ? Les deux prouvent le refus ; le code exact sera noté.
- Le Socket Mode reçoit-il encore les messages **après une reconnexion** (réserve d'ADR 0009) ? À vérifier en premier.

## Preuve réelle prévue (sur votre accord, étape par étape)
1. Déposer le Word synthétique (`benchmark/fixtures/Launch-plan.docx`) et une copie voisine dans le dossier « Fichiers » du canal pilote. Vérifier que l'historique des versions du fichier est disponible (ADR 0005, point 6 : c'est le retour arrière humain d'une écriture en P8).
2. Ajouter la permission application `Files.SelectedOperations.Selected` à l'inscription du bot, puis le consentement administrateur.
3. Attribuer le rôle `read` à l'application sur **le seul** fichier du plan (rompt l'héritage de ce fichier). Retour arrière : supprimer cette permission du fichier, retirer la permission de l'application.
4. Ajouter dans user-secrets `PlanSync:Binding:DriveId`, `PlanSync:Binding:ItemId`, `PlanSync:Binding:PlanVisibleToChannelMembers=true`.
5. `plan-check` (lecture attendue), puis `plan-check --item <copie voisine>` (refus attendu).
6. Pilote `PlanSync-Socket` : d'abord la réserve de reconnexion, puis mention dans un fil A (proposition avec les valeurs **actuelles** du fichier), message sans mention (rien), mention dans un autre canal (rien), fil B (question, rien).
7. Nom du déploiement Foundry, `model-check`, puis le pilote avec `PlanSync-LiveModel` (appels réels au modèle).
