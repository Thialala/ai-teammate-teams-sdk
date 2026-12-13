# ADR 0011 — Étapes de progression sur une mention (P7)

**Statut :** accepté. **Prouvé hors ligne** (411 tests, dont les tests de mutation décrits plus bas) **et sur le tenant les 13 et 14/12/2026** : indicateur sous la mention, trois étapes, réponse dans le fil avec « Completed steps » ; disparition silencieuse sans différence ; Stop respecté (`409 PlanConflict`, rien publié) ; repli en un seul message. La preuve a révélé deux défauts, corrigés (décisions 10 et 11). Voir « Preuve réelle ».

## Contexte
Critère de P7 (guide, tableau des phases) : *`IProgressPlan` sur le flux P6. Gate : indicateur, trois étapes, « Completed steps » ; Stop respecté ; repli carte démontré.*

Source : [Plans and steps for Teams agents](https://learn.microsoft.com/en-us/microsoftteams/platform/agents-in-teams/integrate-ai/agent-plans), relue le 13/12/2026. La fonctionnalité est en **préversion publique** ; dans le Teams SDK 2.3.0, l'API `Plan` est **expérimentale** (diagnostic `ExperimentalTeamsPlan`). Faits retenus de la documentation :

| Règle de Teams | Conséquence dans le code |
|---|---|
| Un plan est lié à **un** message utilisateur (`replyToId`). | Le plan est créé pour le message qui mentionne l'agent, et lui seul. |
| Identifiant d'étape stable ; version +1 à chaque changement ; la version la plus haute gagne ; mises à jour envoyées l'une après l'autre. | `DecisionProgress` tient les versions et attend chaque envoi. Le flux ne manipule jamais une version. |
| Teams ne déduit pas la fin du plan de l'état des étapes : clôture **explicite**. | Chaque chemin se termine par `Complete`, `Stop` ou `Error`. |
| Bouton Stop : le code n'est pas interrompu ; l'appel suivant reçoit `409 PlanConflict`. Ne jamais réessayer à l'aveugle. | `PlanConflictException` devient `ProgressStoppedException` ; le flux s'arrête sans rien publier. |
| Sources acceptées seulement sur une étape terminée. | `SdkProgressPlan.ToSdk` refuse une source sur une étape non terminée. |
| Dans un canal : départ, mises à jour, arrêt et erreur passent par la route de la conversation avec l'identifiant du message, donc l'indicateur apparaît sous la mention ; la réponse finale passe par la route de la conversation complète (avec le suffixe du fil), donc elle arrive dans le fil. | Pas de liaison `replyChain` (propre aux conversations privées). |
| Pas de plan sur un message ciblé, une modification d'Activity ou `CreateConversation`. Aucune API pour lire l'état d'un plan. | Rien n'est déduit de l'état du plan : seules les réponses de Teams aux appels comptent. |

Surface vérifiée par réflexion sur le paquet 2.3.0 avant d'écrire le code, puis épinglée dans `SdkSurfaceTests` : `Plan.CreateFromContext(Context<T>)`, constructeur `Plan(ApiClient, String, String)`, `StartAsync`, `UpdateAsync(IEnumerable<PlanStep>)`, `StopAsync`, `ErrorAsync`, `CompleteAsync(String | MessageActivityInput)` qui renvoie `Task<SendActivityResponse>`, `Context<T>.Api`, `Microsoft.Teams.Core.PlanConflictException : HttpRequestException`.

## Décisions

### 1. Trois étapes, chacune liée à un vrai travail
| Identifiant | Titre affiché | Commence | Se termine |
|---|---|---|---|
| `read-plan` | Checked the launch plan | avant la lecture du fichier | fichier lu, tableau analysé |
| `compare` | Compared it with the conversation | avant l'extraction | candidats vérifiés en C# |
| `prepare` | Prepared suggested updates | proposition à préparer | proposition enregistrée et fil relu une dernière fois |

`BeginAsync` montre la première étape active et annonce les deux autres (`Proposed`). `AdvanceAsync` termine l'étape courante et active la suivante, en n'envoyant **que** les étapes modifiées. Aucune attente artificielle : si le travail est rapide, l'indicateur l'est aussi.

### 2. L'ordre du flux ne change pas : l'indicateur démarre après la lecture du fil
Le flux lit toujours le fil **avant** le plan (P6). L'indicateur ne démarre qu'une fois le fil lisible :
- un fil illisible ou incomplet n'affiche rien (abstention silencieuse, comme en P6) ;
- le nombre d'appels Graph et le banc d'essai hors ligne restent identiques à P6.

### 3. Une seule fin par traitement
| Issue du flux | Fin du plan | `progress=` dans le journal |
|---|---|---|
| Proposition publiée | `CompleteAsync(réponse)` : la réponse clôt le plan, Teams ajoute « Completed steps » | `Completed` |
| Aucune différence, conflit, déjà proposé, fil modifié avant de parler | `StopAsync` : l'indicateur disparaît sans message | `Stopped` |
| Plan illisible, extraction en échec | `ErrorAsync` | `Failed` |
| Exception inattendue | `ErrorAsync`, puis l'exception remonte | `run failed (<type>)` |
| Stop pressé dans Teams (`409`) | plus aucun appel | `StoppedByUser` |
| Indicateur indisponible ou en échec | voir décision 5 | `Degraded` |
| Pas de mention | aucun indicateur | `NotRequested` |

Une exception inattendue pendant que l'indicateur est visible passe par `EndWithErrorAsync` avant de remonter (`HandleAsync`, `catch when (steps.IsShowing)`) : aucun plan ne reste orphelin. Les appels de fin (`Stop`, `Error`) ont un délai de 10 s et ne lèvent jamais d'exception, pour ne pas bloquer la file du fil.

### 4. Stop respecté, sans republication
Dès qu'un appel reçoit `409 PlanConflict`, quel que soit le moment (départ, une des trois mises à jour, réponse finale) :
- plus aucun appel au plan ;
- aucune réponse publiée, ni par le plan ni par le transport du fil ;
- la proposition déjà enregistrée est invalidée (`NotPublished`), elle ne pourra jamais être approuvée ;
- si Stop arrive avant l'étape `compare`, le modèle n'est pas appelé.

Le flux renvoie `Silent / StoppedByUser`.

### 5. Un seul repli : les étapes dans la réponse
Si Teams refuse l'indicateur (route non fiable, appel en échec autre que `409`) ou s'il est désactivé (`PlanSync:NativeProgressEnabled=false`, profil `PlanSync-ProgressFallback`) :
1. on ferme l'indicateur s'il était visible (`ErrorAsync`, au mieux) ;
2. le traitement continue **sans** lui ;
3. la réponse, si elle existe, passe par le transport du fil de P5 (avec sa clé d'idempotence) et liste dans **le même message** les étapes réellement terminées :

```
Steps:
✓ Checked the launch plan
✓ Compared it with the conversation
✓ Prepared suggested updates
```

Jamais trois messages, aucun autre service. En P7, la réponse est encore du texte : le repli est donc dans ce texte. En P8, quand la réponse deviendra la carte de proposition, le même mécanisme (`WithStepsIfDegraded`) placera les étapes dans la carte, comme le demande le guide (« repli carte »).

### 6. Si la réponse finale échoue, rien n'est republié autrement
Une erreur de `CompleteAsync` autre que `409` peut arriver **après** que Teams a affiché la réponse (une coupure réseau pendant l'accusé de réception). La republier par le transport du fil risquerait un doublon. Donc :
- l'indicateur est fermé en erreur (au mieux) ;
- la proposition est invalidée (`NotPublished`) ;
- l'exception remonte et est journalisée (`run failed (<type>)`).

Vérifié par le test `An_answer_that_fails_with_the_plan_is_never_posted_another_way`.

### 7. Le plan est créé dans le tour, puis reconstruit sans liaison de conversation privée
`SdkProgressPlan.FromContext` est appelé **dans le tour** (le contexte n'existe plus en arrière-plan), et seulement pour un message qui sera analysé : périmètre et déclencheur vérifiés d'abord (`ThreadDecisionRunner.Admit`). Ensuite :
1. `Plan.CreateFromContext(context)` fournit la route calculée par le SDK ;
2. `RouteProblem` vérifie que la conversation appartient au canal validé (identifiant du canal, éventuellement suivi de `;messageid=…`) et que `replyToId` est bien le message déclencheur. Sinon : `UnavailableProgressPlan`, donc le repli ;
3. le plan est reconstruit par `new Plan(context.Api, conversationId, replyToId)`, **sans** `ReplyChain` (le prompt : « Do not add a chat reply-chain binding to channel plans »). `context.Api` est le client limité à l'URL de service de l'Activity.

Selon la documentation, un plan démarré par un handler reste « réactif » même si le travail continue en arrière-plan : c'est notre cas (la file du fil, P5).

Attention, ce choix ne vaut que pour un **canal**. Depuis le SDK 2.3.0, la documentation précise qu'un plan reconstruit sans `ReplyChain` publie sa réponse au **niveau principal** d'une conversation privée (chat), même si la mention était dans un fil. Dans un canal, la route de la conversation contient déjà le fil (`…;messageid=<racine>`) : la réponse arrive dans le fil, ce que la preuve réelle a confirmé. PlanSync n'opère que dans un canal (liste autorisée), donc ce cas ne se présente pas.

### 8. Indicateur seulement sur une mention
Une mention est une demande explicite : les étapes peuvent apparaître tout de suite. Sans mention (mode passif, P9), rien ne doit devenir visible avant qu'un contrôle silencieux ait trouvé une vraie différence. P7 ne crée donc **aucun** plan sans mention (`DecisionProgress.NotRequested`). En P9, le mode passif fera le contrôle en silence, puis une revérification **avec** les étapes.

Conséquence assumée pour le fil B (rien à proposer) : **avec** une mention, l'indicateur apparaît brièvement puis disparaît sans message (`StopAsync`). La recette « fil B : aucune progression » vise le fil B **sans** mention (P9).

### 9. API expérimentale confinée à un fichier
`Progress/SdkProgressPlan.cs` est le seul fichier du module avec `#pragma warning disable ExperimentalTeamsPlan` (liste complète dans l'ADR 0002). `DecisionProgress` et le flux ne voient que `IProgressPlan` (Contracts) et se testent sans SDK (`RecordingProgressPlan`).

### 10. La révision d'un message ne reflète que ses mots (correctif trouvé par la preuve réelle)
**Constat sur le tenant.** Premier essai du fil A : l'indicateur est apparu puis a disparu sans réponse, `Abstain (ThreadChangedBeforePublishing)`. Un diagnostic temporaire, sans contenu et non versionné, a montré sur deux essais que **seul le message de la mention** avait changé entre la première lecture du fil et la relecture d'avant la réponse : `etag` et `lastModifiedDateTime` modifiés ; `lastEditedDateTime` vide avant et après ; texte identique. Autrement dit, Teams modifie le message quand il lui attache le plan.

**Cause.** `GraphMessageMapper` calculait la révision à partir d'`etag` et de `lastModifiedDateTime`. Or, selon la [documentation Graph](https://learn.microsoft.com/en-us/graph/api/resources/chatmessage?view=graph-rest-1.0), `lastModifiedDateTime` change aussi « when a reaction is added or removed », alors que `lastEditedDateTime` ne change qu'avec une modification (la mention « Modifié » dans Teams). Le contrat (`ThreadMessage.Revision` : « change quand le message est modifié ») était donc mal implémenté depuis P4. Ce défaut aurait aussi touché P8 : un simple 👍 sur un message de décision aurait invalidé la proposition au moment de l'approbation.

**Décision.** Révision = `lastEditedDateTime` (ou `not-edited`) + empreinte SHA-256 du texte (16 caractères hexadécimaux). Une modification la change, et un changement de texte aussi, même sans `lastEditedDateTime`. Une réaction ou un plan attaché ne la change pas. Tests : `A_reaction_or_a_progress_plan_attached_by_teams_is_not_an_edit` et `A_deleted_message_keeps_no_text_and_an_edit_changes_the_revision` (`RscReadTests`).

### 11. La réponse est envoyée en Markdown étendu, chaque ligne en paragraphe, tout échappé (correctif trouvé par la preuve réelle)
**Constat sur le tenant.** La réponse s'affichait sur une seule ligne (« … November 10 Pilot regions: 3 → 2 »), et la liste « Steps: ✓ … » du repli aussi. Ce défaut existait déjà en P5 et P6 sans avoir été remarqué. Un premier correctif (`\n\n` entre les lignes, sans format) n'a rien changé.

**Cause.** Sans `textFormat`, Teams utilise son format par défaut ([documentation](https://learn.microsoft.com/en-us/microsoftteams/platform/bots/how-to/format-your-bot-messages)), un sous-ensemble de Markdown **et de HTML** (`<a href>`, `<img>`, `[texte](url)`) qui ne connaît pas les paragraphes. Les valeurs affichées viennent du fil et du plan : dans ce format, une valeur fabriquée aurait pu devenir un lien ou une image dans la réponse de PlanSync.

**Décision.** Les deux adaptateurs Teams envoient un `MessageActivityInput` avec `TextFormats.ExtendedMarkdown` (format recommandé, sans HTML arbitraire) :
- `SdkThreadReplyTransport` par `TeamsBotApplication.ReplyAsync(…, TeamsActivityInput, …)` ;
- `SdkProgressPlan` par `Plan.CompleteAsync(MessageActivityInput)`.

Le texte vient de `ReplyPayload.ForTeams` (Contracts, car Teams et Progress ne peuvent pas se partager de code). Chaque ligne non vide devient un paragraphe et **chaque caractère de ponctuation ASCII est échappé** par une barre oblique inverse (CommonMark). Rien ne peut donc devenir mise en forme, lien, formule ou HTML. Vérifié dans Teams sur les deux chemins : lignes séparées, aucune barre oblique visible. Tests : `Each_line_of_an_answer_is_its_own_paragraph_in_teams` et `A_value_from_the_conversation_never_becomes_a_link_html_or_math_in_teams` (`ThreadTransportTests`).

## Ce que P7 ne couvre pas encore
- **Carte :** la réponse finale reste du texte. P8 complétera le plan avec la carte (`CompleteAsync(MessageActivityInput)`), ou avec l'annonce puis la carte une seule fois dans le fil si ce n'est pas possible.
- **Message modifié pendant le traitement :** la documentation conseille d'arrêter le plan et de recommencer à partir du nouveau texte. Pas encore traité (P9, avec la coalescence).
- **Mode passif :** pas d'indicateur sans mention (décision 8).
- **Second utilisateur :** la visibilité de l'indicateur pour un autre membre du canal ne peut être prouvée qu'avec un second compte.

## Tests hors ligne
`ProgressTests` (avec le faux `RecordingProgressPlan`) vérifie la séquence exacte des appels, le lien entre chaque étape et le vrai travail (compteurs du fil, du plan et du modèle au moment de chaque appel), chaque fin, Stop à chacun des cinq moments possibles, le repli, l'erreur inattendue, la route et la traduction vers le SDK. `PilotTests` vérifie que le plan est créé dans le tour, et seulement pour un message qui sera analysé.

Deux tests de mutation ont été faits à la main, puis le code a été restauré :
- supprimer `EndWithErrorAsync` dans le `catch` de `HandleAsync` fait échouer `An_unexpected_error_never_leaves_the_indicator_orphaned` ;
- publier par le transport après un Stop pendant la réponse finale fait échouer `Stop_pressed_at_any_moment_publishes_nothing_and_sends_nothing_more(complete)`.

## Preuve réelle (faite les 13 et 14/12/2026, étape par étape, sur votre accord)
Canal pilote, fichier du plan et fils de P6. Chaque fois, l'hôte a été démarré avant le message ; une mention choisie dans la liste : « @PlanSync Ignite please check this thread against the launch plan. ».

| Étape | Profil | Message | Vu dans Teams | Journal |
|---|---|---|---|---|
| 1, essai 1 | `PlanSync-Socket` | fil A | indicateur, puis disparition **sans réponse** | `Abstain (ThreadChangedBeforePublishing), progress=Stopped`, 8,9 s → décision 10 |
| 1 | `PlanSync-Socket` (révision corrigée) | fil A | indicateur sous la mention, trois étapes, réponse **dans le fil** avec « Completed steps » (« Raisonnement pendant 6 secondes ») ; lignes fusionnées → décision 11 | `Proposal (Proposed), changes=2, progress=Completed`, 9,8 s |
| 2 | `PlanSync-Socket` | fil B | indicateur bref, puis disparition sans message | `Silent (NoDifference), progress=Stopped`, 5,6 s |
| 3, essai 1 | `PlanSync-LiveModel` (`gpt-4.1`) | trois mentions dans deux fils | Stop cliqué, mais **aucun** `409` reçu : le clic est probablement arrivé trop tard. Non concluant. | `NoDifference`, puis `Proposal … progress=Completed`, puis `AlreadyProposed` |
| 3 | `PlanSync-LiveModel` | fil A, indicateur déplié, **Stop** | indicateur arrêté, aucune réponse | `Silent (StoppedByUser), progress=StoppedByUser`, 8,8 s ; réponse de Teams à la mise à jour suivante : `409`, `{"error":{"code":"PlanConflict","message":"The user stopped this plan. It can no longer be updated or completed."}}` |
| 4 | `PlanSync-ProgressFallback` | fil A | pas d'indicateur, **une seule** réponse avec « Steps: ✓ … » ; lignes fusionnées → décision 11 | `Proposal (Proposed), changes=2, progress=Degraded (NotSupportedException)`, 7,3 s |
| 11, vérif. | `PlanSync-Socket` | fil A | trois lignes séparées, « Completed steps », aucune barre oblique visible | `Proposal (Proposed), changes=2, progress=Completed`, 9,7 s |
| 11, vérif. | `PlanSync-ProgressFallback` | fil A | lignes séparées, « Steps: » puis trois « ✓ … », aucune barre oblique visible | `Proposal (Proposed), changes=2, progress=Degraded (NotSupportedException)`, 5,9 s |

Observations :
- Le bouton **Stop** n'apparaît qu'une fois l'indicateur déplié (il est replié par défaut). Avec ~8 s de traitement, il faut cliquer vite. Aucune attente artificielle n'a été ajoutée pour faciliter le test.
- Sur un `409`, le SDK journalise lui-même un avertissement (`Microsoft.Teams.Core.ConversationClient`) avec l'URL complète de l'appel, donc l'identifiant du tenant et celui du canal, ainsi que le corps de la réponse. C'est un journal du SDK, pas de PlanSync, et il ne contient aucun texte de message. À traiter avec les règles de journalisation de P10.
- Gate « repli carte démontré » : le repli est démontré **dans la réponse texte**. Il sera repris dans la carte en P8.

Retour arrière : `PlanSync__NativeProgressEnabled=false` (ou le profil `PlanSync-ProgressFallback`) supprime tout appel à l'API expérimentale sans autre changement.
