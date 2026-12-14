# ADR 0012 — Carte de proposition, Review, Approve et écriture gardée du plan (P8)

**Statut :** accepté. **Prouvé hors ligne** (P8a, puis 498 tests après P8c) et **en partie sur le tenant** :
- **P8b** (14/12/2026, écritures désactivées puis approbateur fictif) : carte acceptée comme clôture du plan de progression, Approve grisé, clics reçus par le Socket Mode, revue publiée dans le fil, refus privé d'un non-approbateur, carte remplacée pour tout le monde quand une preuve a changé. Défaut révélé et corrigé : Teams n'envoie pas le GUID de l'équipe avec un clic (décision 3) ;
- **P8c** (14-15/12/2026, droit `write` sur le seul fichier du plan) : session gardée, `412` sur version périmée, voisin invisible, réécriture, et la fenêtre entre session et envoi mesurée. Défaut révélé et corrigé : un fichier ouvert dans Word refuse l'envoi (`423`), ce qui aurait fermé la carte en « issue inconnue » (décision 5, issue `Locked`).

Voir « Preuve réelle ». Reste, sur votre accord : **P8d**, l'approbation de bout en bout.

Cet ADR complète l'ADR 0005 (garde-fous d'écriture), sans le remplacer.

## Contexte
Critère de P8 (guide, tableau des phases) : *carte, approbateurs, mode applicatif ou proposition seule (§5). Gate : une seule écriture par approbation ; refus non habilité ; conflit détecté ; version précédente restaurable.*

Jusqu'à P7, la proposition était un **texte**. P8 en fait une **carte Adaptive** avec deux boutons. « Approve » est le **seul** chemin qui écrit dans le fichier Word.

Surface du SDK Teams 2.3.0 vérifiée par réflexion avant d'écrire le code, puis épinglée dans `SdkSurfaceTests` :
- `TeamsBotApplication.OnAdaptiveCardAction` reçoit `InvokeActivity<AdaptiveCardActionValue>` ; `AdaptiveCardAction` porte `Verb` et `Data` ;
- `AdaptiveCardResponse.CreateMessageResponse(message, 200)` est la réponse **au seul cliqueur** ;
- `ApiClient.ForServiceUrl(uri).Conversations.UpdateActivityAsync(conversationId, activityId, TeamsActivityInput, …)` remplace un message existant ;
- `MessageActivityInput.WithAdaptiveCardAttachment(JsonElement, …)` sérialise la carte telle quelle (`application/vnd.microsoft.card.adaptive`).

Côté Graph, l'ADR 0005 avait relevé que `If-Match` est documenté pour `createUploadSession`, **pas** pour le `PUT /content` simple. C'est donc la session d'envoi qui porte la garde de version.

## Décisions

### 1. Une carte, trois messages possibles, aucune valeur dans les boutons
| Carte | Quand | Contenu |
|---|---|---|
| **Proposition** (`ProposalCards.Proposal`) | réponse à la mention | « Launch plan updates », tableau Change \| Current \| Proposed, résumé, boutons **Review changes** et **Approve** |
| **Revue** (`ProposalCards.Review`) | clic sur Review | chaque changement, les messages qui l'énoncent et ceux qui le confirment (citation coupée à 280 caractères), lien vers le plan |
| **Mise à jour** (`ProposalCards.Updated`) | après l'écriture | « Launch plan updated. », version, lien vers le plan |

Règles de sûreté de chaque carte :
- un bouton ne porte **que** son verbe (`review` ou `approve`) et l'identifiant **opaque** de la proposition (32 caractères hexadécimaux, aléatoires). Les valeurs restent sur le serveur (`ProposalStore`). Une carte modifiée ou rejouée ne peut donc pas faire écrire autre chose ;
- toute valeur venue du plan, de la conversation ou de Teams (libellé, valeur, citation, nom, version) est un `TextRun`. Adaptive Cards n'interprète jamais le Markdown d'un `TextRun` : aucune valeur ne devient lien ou mise en forme. Un `TextBlock` (qui lit le Markdown) ne contient qu'une phrase fixe de l'application ;
- seul un lien `https` absolu devient un bouton « Open the launch plan ».

La carte de proposition change d'état **pour tout le monde**, en remplaçant le message (`UpdateActivity`) :

| État (`CardPhase`) | Ce que tout le monde voit | Boutons |
|---|---|---|
| `Pending` | le tableau ; si les écritures sont désactivées, « Approve is unavailable: PlanSync can only suggest updates for now. » | Review ; Approve (désactivé si écritures off) |
| `Applying` | « Approved. PlanSync is checking the thread and the plan before updating it. » | aucun |
| `Approved` | « Approved by {nom} », date et heure (chacun dans son fuseau, `{{DATE()}}` / `{{TIME()}}`), version | aucun |
| `Closed` | la raison (proposition plus valable, issue à vérifier à la main) | aucun |

### 2. La carte reste la réponse du plan de progression (P7)
Avec l'indicateur natif, la carte **clôt le plan** : Teams ajoute « Completed steps » dessous. Sans indicateur (mode dégradé), la carte liste elle-même les trois étapes (`DecisionProgress.ListedSteps`).

Si Teams refuse une carte comme clôture du plan (`400`, traduit en `ProgressCardRefusedException`) :
1. le plan est clos par le texte du résumé ;
2. la carte part **une fois** par le transport du fil, avec l'identifiant de la proposition comme clé d'idempotence.

L'identifiant du message de la carte est enregistré (`ChangeProposal.CardId`). Un clic venu d'un autre message est refusé (`WrongCard`), même avec le bon identifiant de proposition.

### 3. Un clic est lu dans l'Activity authentifiée, jamais dans la carte
`InboundCardActionReader` construit le clic à partir de l'Activity (authentifiée par le SDK) :

| Élément | Source | Refus si |
|---|---|---|
| tenant, canal | `channelData` | absent, ou conversation qui n'est pas un canal |
| équipe (GUID) | `channelData.team.aadGroupId` ; **à défaut** (cas réel des clics, P8b), l'équipe du canal lié, **seulement** si le clic vient exactement de ce canal (`channel.id`, comparaison exacte) dans ce tenant. Un identifiant de canal n'appartient qu'à une équipe : rien n'est deviné. Le journal dit `team from Activity` ou `team from BoundChannel`. | absent et canal différent du canal lié |
| racine du fil | `replyChain.id`, sinon `conversation.id` exactement de la forme `{canal};messageid={chiffres}` | absente ou forme inattendue (jamais devinée) |
| message de la carte | `replyToId` | absent |
| personne | `from.aadObjectId` (identifiant d'objet Entra) | absent → le clic est lu, mais ne sera jamais celui d'un approbateur |
| nom | `from.name` | affichage seulement, jamais une autorisation |
| verbe, proposition | `Action.Execute` : `verb`, `data.proposal` | verbe autre que `review` / `approve` exactement ; identifiant mal formé |

Le journal indique d'où viennent la racine (`thread root from ReplyChain` ou `ConversationId`) et l'équipe. Un clic rejeté est journalisé avec sa **forme** (`InboundCardActionReader.ShapeOf` : quels champs sont présents, `yes`/`no`, jamais une valeur).

### 4. Réponse immédiate et privée ; le travail en arrière-plan dans la file du fil
Teams attend la réponse à un clic en quelques secondes ; les vérifications appellent Graph et le modèle. Le clic est donc coupé en deux (`CardActionRunner`) :

```
Dans le tour du clic (millisecondes, ni Graph ni modèle)
  1. déduplication             même Activity livrée deux fois → « Your selection was already received. »
  2. lecture du clic           rejet → « This action is not available here. »
  3. liste autorisée           tenant / équipe / canal liés, sinon même réponse, sans chercher la proposition
  4. Approve : Claim           vérification du clic → écritures activées ? → réservation atomique Pending → Applying
     Review  : Request         vérification du clic → une seule revue par proposition
  5. mise en file              dans la ThreadWorkQueue de CE fil ; file pleine → réservation rendue, « busy »
  6. réponse privée            message au seul cliqueur (invoke response 200)

En arrière-plan, dans la file du fil
  Approve : ApprovalFlow.ApplyAsync      (décision 5)
  Review  : ReviewFlow.PostAsync         (décision 6)
```

| Cas | Réponse privée |
|---|---|
| approbateur, écritures activées | « Approval received. PlanSync is checking the thread and the plan before updating it. » |
| écritures désactivées | « Approve is unavailable: PlanSync can only suggest updates for now. » |
| non-approbateur | « Only the plan's approvers can approve these updates. » (rien sur l'état de la proposition) |
| proposition inconnue ou expirée (dont après redémarrage) | « This proposal expired. Mention PlanSync to check the thread again. » |
| déjà approuvée, en cours ou invalidée | « This proposal can no longer be approved. » |
| autre fil, autre carte, hors liste | « This action is not available here. » |
| erreur inattendue | « PlanSync could not handle this selection. Nothing was changed. Try again in a moment. » |

### 5. Approve : revérifier tout, écrire une fois
`ApprovalFlow.ApplyAsync`, dans l'ordre :
1. carte « Applying » (boutons retirés) ;
2. **relecture du plan** : même version, mêmes valeurs actuelles dans les cellules à changer ;
3. **relecture du fil** : racine présente, messages-preuves inchangés (révision = les mots, ADR 0011) ;
4. **nouvelle analyse** : le fil mène encore exactement aux mêmes changements (ni retrait, ni conflit) ;
5. **écriture** : une seule, gardée par la version sur laquelle la proposition a été faite (décision 7) ;
6. carte « Approved », toute autre proposition en attente sur ce fichier fermée, puis « Launch plan updated. » dans le fil.

Une proposition se réserve **une** fois (`TryClaim`, atomique) : un double clic, une double livraison ou deux approbateurs simultanés donnent exactement une écriture.

| Issue | Proposition | Carte | Nouveau clic possible ? |
|---|---|---|---|
| vérification impossible (Graph ou modèle injoignable) | rendue (`Pending`) | « … could not check … Nothing was updated. Select Approve to try again. » | oui |
| fil ou plan changé, retrait, conflit, autres changements | invalidée | la raison, ex. « The plan changed since this proposal. Nothing was updated. … » | non |
| écrit (`Written`) | appliquée | « Approved by … », version | non |
| conflit de version ou valeur changée **pendant** l'écriture | invalidée (`DocumentChanged`) | « The plan changed … » | non |
| fichier protégé, droit retiré (`Refused`) | invalidée (`WriteRefused`) | « The launch plan could not be updated: the file is protected or no longer shared with PlanSync. » | non |
| **fichier ouvert dans Word** ou extrait (`423`, `Locked`, P8c) | rendue | « The launch plan is open for editing, so it could not be updated. Nothing was updated. Close it in Word, then select Approve again in a minute. » | oui, une fois le fichier fermé |
| **rien écrit**, prouvé par relecture (`NotWritten`) | rendue | « … Select Approve to try again. » | oui (décision humaine, pas un nouvel essai automatique) |
| **issue inconnue** (`Unknown`) | reste `Applying` pour toujours | « PlanSync could not confirm whether the launch plan was updated. Check the file's version history. » | **non** : jamais réessayé |

Un échec de mise à jour de la carte ou de la confirmation est **rapporté** (`CardUpdated`, `ConfirmationPosted`) et ne provoque **jamais** une seconde écriture.

### 6. Review : lecture seule, sur les messages tels qu'ils sont maintenant
`ReviewFlow` ne lit **ni n'écrit** le plan. Il relit le fil :
- racine supprimée ou message-preuve modifié → la proposition est invalidée (`SourceChanged`) et la carte fermée : on ne cite jamais un message qui ne dit plus ce qu'il disait ;
- fil illisible → rien publié, un nouveau clic est possible ;
- sinon → la carte de revue est publiée **dans le fil**, une seule fois par proposition (clé `{proposition}:review`).

Tout membre du fil peut demander la revue : elle ne montre que des messages du fil et le lien vers le plan, que les membres du canal voient déjà (confirmation d'audience, ADR 0010).

### 7. Écriture gardée côté service : session d'envoi avec `If-Match`
`GraphPlanDocumentStore.ReplaceValuesAsync` :
0. attend que toute autre écriture **de ce fichier** par ce processus soit terminée (un verrou par fichier) : deux approbations venues de deux fils ne peuvent pas ouvrir chacune une session sur la même version, puis s'écraser (défaut trouvé par la revue de code de P8a, test `Two_approvals_of_the_same_file_never_overwrite_each_other`) ;
1. relit le fichier (version et octets) ; version différente de celle de la proposition → `VersionConflict`, **aucune** requête d'écriture ;
2. `PlanTableWriter.ApplyEdits` ne change **que** les cellules approuvées, et refuse si une cellule ne contient plus l'ancienne valeur attendue ;
3. `GraphFileWriter.ReplaceAsync` :
   - `POST /drives/{drive}/items/{item}/createUploadSession` avec `If-Match: {eTag de la proposition}` et `conflictBehavior=replace` ; `412` → `PreconditionFailed` ; `423` → `Locked` ;
   - `PUT` des octets en **un** morceau vers l'`uploadUrl`, **sans** jeton Graph (URL pré-authentifiée, `https` obligatoire, redirection non suivie) ;
   - `200`/`201` avec `eTag` → `Replaced` ; `409`/`412` → rien écrit ; `423` → `Locked`, rien écrit (un refus : aucune relecture nécessaire) ; autre statut, coupure réseau, délai dépassé → **incertain** ;
   - session supprimée (au mieux) si l'envoi n'a pas abouti.
4. une issue **incertaine** est tranchée par une **relecture**, jamais par un nouvel envoi :
   - même version qu'avant → `NotWritten` ;
   - chaque cellule modifiée contient sa nouvelle valeur → `Written` ;
   - sinon, ou relecture impossible → `Unknown`.
5. après `Written`, le numéro de version que les gens voient (« 2.0 ») est lu dans l'historique (`versions`, plus haut `majeur.mineur`). C'est **au mieux** : historique illisible → l'écriture reste réussie, sans numéro.

**Fenêtre résiduelle, mesurée en P8c.** La documentation garantit la vérification de version à l'**ouverture** de la session, pas à l'arrivée des octets. Entre les deux, PlanSync attend quelques millisecondes (la session est ouverte juste avant l'envoi), et le verrou par fichier ferme cette fenêtre pour les écritures de PlanSync lui-même. Sur le tenant :
- **une personne qui modifie le plan dans Word** pendant la fenêtre : son enregistrement passe, puis SharePoint **refuse** nos octets (`423 Locked`) tant que Word tient le fichier ouvert. Son travail n'est pas écrasé (`write-check --race`) ;
- **une autre application qui écrit par session d'envoi** : SharePoint refuse d'ouvrir une seconde session (`409`) tant que la nôtre est ouverte (`write-check --race-self`) ;
- **reste, en théorie** : un auteur qui ne tient ni verrou ni session (envoi simple) et enregistre exactement dans ces millisecondes. Non mesuré. Son enregistrement resterait dans l'historique des versions, restaurable par un humain (ADR 0005, décision 6).

### 8. Écritures désactivées par défaut ; approbateurs par identifiant d'objet
- `PlanSync:WritesEnabled=false` par défaut. Seul le profil `PlanSync-Write` l'active (vérifié par `TeamsDeliveryTests`).
- `PlanSync:Binding:ApproverObjectIds` : identifiants d'objet Entra (GUID), jamais une adresse ou un nom (une adresse peut changer de titulaire). Un identifiant qui n'est pas un GUID empêche le démarrage ; écritures activées sans approbateur aussi.
- Le démarrage annonce le mode : `[pilot] Writes: ON for n approver(s). …` ou `[pilot] Writes: OFF (PlanSync:WritesEnabled=false). Approve is shown disabled; Review changes works. …`.

### 9. Une commande d'opérateur pour les preuves de l'ADR 0005 : `write-check`
Elle n'imprime que des codes et des statuts HTTP (jamais une valeur du plan, un eTag, une URL ou un jeton) :

| Commande | Ce qu'elle fait | Attendu | Modifie le fichier ? |
|---|---|---|---|
| `write-check` | ouvre une session avec la version **actuelle**, puis la supprime ; essaie de lire l'historique | `session-opened` | non |
| `write-check --stale` | même chose avec une version **ancienne** | `PreconditionFailed` (412) | non |
| `write-check --item <id>` | même chose sur un **autre** fichier du même dossier | `Refused` (403/404) | non |
| `write-check --rewrite` | renvoie les **mêmes** octets | `Replaced`, une nouvelle version, même contenu | oui (contenu identique) |
| `write-check --race <s>` | ouvre la session, **surveille la version** (toutes les 2 s, `<s>` ≤ 300) jusqu'à ce que vous enregistriez une modification jetable, puis envoie ; sans enregistrement vu, n'envoie rien | `window-exists`, `guarded-at-upload` ou `locked-at-upload` | oui |
| `write-check --race-self` | ouvre la session A ; l'application écrit les mêmes octets par une session B ; puis envoie A | `window-exists`, `guarded-at-upload` ou `one-session-at-a-time` | oui (contenu identique) |

## Conséquences
- Le droit `write` sur le fichier est un **changement de permission sur le tenant** (P8c) : il ne se fait que sur votre accord, sur le seul fichier du plan, avec retour arrière (repasser le rôle à `read`).
- Les propositions restent **en mémoire** : après un redémarrage, toute carte devient inerte (« This proposal expired… »). C'est voulu (ADR 0003).
- Une issue `Unknown` demande une vérification humaine de l'historique ; c'est le prix de la règle « jamais deux écritures ».
- Le nom affiché sur la carte vient de Teams au moment du clic ; seul l'identifiant d'objet a servi à autoriser.

## Preuve réelle

### P8b — carte et clics, sans écriture (14/12/2026)
Canal pilote, fil A (celui de P6 et P7), extracteur à règles. Un **approbateur fictif** (GUID inventé) dans les user-secrets : votre compte n'est pas approbateur ; le fichier reste en lecture seule (rôle `read`). Rien ne pouvait être écrit.

| Étape | Profil | Vu dans Teams | Journal |
|---|---|---|---|
| 1. Mention | `PlanSync-Socket` (écritures off) | carte « Launch plan updates », tableau, Approve **grisé** (le clic ne fait rien) | `Proposal (Proposed), changes=2, progress=Completed` (18,5 s) : la carte clôt le plan de progression |
| 2. Review | `PlanSync-Socket` | « This action is not available here. », pas de revue | `Card click rejected (NoTeam)` ×2 : **défaut** |
| 3. Après correctif : Review sur la carte d'avant le redémarrage | `PlanSync-Socket` | — | `Card Review … Refused.UnknownProposal (thread root from ReplyChain, team from BoundChannel)` |
| 4. Nouvelle mention, Review | `PlanSync-Socket` | message privé, puis « Review of the suggested launch plan updates » dans le fil : les deux changements, la source et la confirmation citées, « Open the launch plan » ouvre le plan | `card Review -> Posted` (3,2 s) |
| 5. Nouvelle mention, Approve | `PlanSync-Write` (écritures on, approbateur fictif) | « Only the plan's approvers can approve these updates. », la carte ne change pas | `Card Approve … Refused.NotAnApprover` ×4 |
| 6. Même mention répétée | `PlanSync-Write` | aucune nouvelle carte | `Silent (AlreadyProposed)` |

**Test complet sur un fil neuf** (même session, profil `PlanSync-Write`, approbateur fictif), messages postés par vous :

| # | Action | Vu dans Teams | Journal |
|---|---|---|---|
| 1-2 | nouveau post « We need to move the beta launch to November 10. The pilot will also be limited to two regions. », puis réponse « Agreed. » | rien | `notTriggered=2` |
| 3 | mention choisie dans la liste | indicateur, puis la carte : « I found two differences… », `Beta launch: November 3 → November 10`, `Pilot regions: 3 → 2`, Review et Approve (cliquable) | `Proposal (Proposed), changes=2, progress=Completed` (9,5 s) |
| 4 | Approve | « Only the plan's approvers can approve these updates. », carte inchangée | `Refused.NotAnApprover` |
| 5-6 | premier message modifié (« … Thanks. »), puis Review | **la carte est remplacée pour tout le monde** : tableau, note « A message this proposal relies on was edited or deleted. Nothing was updated. Mention PlanSync to check the thread again. », plus de boutons ; aucune revue publiée | `card Review -> Invalidated` (3,9 s) |

**Ce que la preuve a appris :**
1. **Les clics arrivent par le Socket Mode**, avec `channelData.replyChain.id` (racine du fil) et `replyToId` (le message de la carte).
2. **Teams n'envoie pas `team.aadGroupId` avec un clic**, alors qu'il l'envoie avec un message. Le lecteur rejetait donc tous les clics (`NoTeam`). Correctif (décision 3) : l'équipe du canal lié, pour un clic venu exactement de ce canal et de ce tenant ; tests `Without_a_team_guid_the_team_is_the_bound_channel_team_for_a_click_from_that_channel_only` et `The_shape_of_a_click_names_what_is_present_never_a_value`.
3. `isEnabled=false` est respecté : Approve est grisé et inerte.
4. Teams accepte une carte comme réponse qui clôt le plan de progression : le repli de la décision 2 n'a pas servi.
5. **`UpdateActivity` avec l'identifiant du canal (sans suffixe de fil) remplace la carte pour tout le monde.**
6. Un message modifié est détecté au clic sur Review : la proposition est fermée au lieu d'être citée.

**Pas encore prouvé :** l'affichage du message privé « PlanSync is posting the review in this thread. » (non vu, alors que les refus s'affichent ; hypothèse non prouvée : la carte, remplacée moins de 4 s après, masque ce bandeau) et de « This proposal expired… » (le journal montre la réponse envoyée). Toujours pas de second compte.

Pendant la session, le Socket Mode a perdu plusieurs fois ses trois régions (réseau) ; il s'est reconnecté seul, sans perte observée.

### P8c — droit `write` et `write-check` (14-15/12/2026)
Sans Teams ni modèle. Le rôle de l'application sur **le seul** fichier du plan est passé de `read` à `write` par vous, dans votre terminal (Microsoft Graph PowerShell, délégué `Files.ReadWrite.All`) : `PATCH /drives/{d}/items/{plan}/permissions/{id}` avec `{"roles":["write"]}`, la même attribution (même identifiant), relue ensuite. Retour arrière : le même `PATCH` avec `["read"]`.

| # | Commande | Résultat | Ce que ça prouve |
|---|---|---|---|
| 0 | `write-check`, **avant**, rôle `read` | `Refused 403` ; `versionHistory=readable` | la lecture seule n'autorise pas l'écriture ; l'historique se lit déjà avec `read` |
| 1 | `write-check` | `session-opened 200`, session supprimée | le rôle `write` sur un fichier suffit à `createUploadSession` |
| 2 | `write-check --stale` | `PreconditionFailed 412` | **le service** refuse une version périmée |
| 3 | `write-check --item <copie voisine>` | `Refused 404` | pour l'application, le voisin n'existe pas (comme en lecture, ADR 0010) |
| 4 | `write-check --rewrite` | `Replaced 200`, `versionChanged=True`, `newVersionMatches=True`, 2 lignes avant et après, `versionLabel=3.0` ; `plan-check` relit le plan | preuve (a) de l'ADR 0005 : une écriture produit exactement une nouvelle version, lisible |
| 5 | `write-check --race 300`, vous dans Word pour le web : « race test » sous le tableau, enregistré | modification vue après ~72 s ; envoi refusé **`423`** (classé `Uncertain` par le code d'alors) ; le fichier garde **votre** version, 2 lignes | **défaut** : voir ci-dessous |
| 6 | `write-check` juste après | `session-opened 200` | le verrou de Word n'empêche pas d'ouvrir une session : il bloque l'envoi des octets |
| 7 | `write-check --race-self` | session B refusée **`409`** pendant que A était ouverte ; rien envoyé, version inchangée | une seule session d'envoi à la fois sur un fichier |
| 8 | `write-check` juste après | `session-opened 200` | le `409` venait bien de la session A |

**Défaut trouvé et corrigé.** Un `423` à l'envoi tombait dans « autre statut → incertain ». La relecture voyait alors une version qui n'était pas la nôtre (celle de la personne dans Word) et concluait `Unknown`. Résultat : la carte aurait été fermée pour toujours avec « could not confirm whether the launch plan was updated », alors que rien n'avait été écrit. Et un `423` à l'ouverture de session donnait `Refused`, qui ferme aussi la carte, pour une cause pourtant passagère. Correctif : une issue `Locked` (`UploadOutcome`, `DocumentWriteOutcome`, `ApprovalOutcome`), à l'ouverture comme à l'envoi. Rien n'est écrit et il n'y a aucune relecture. La proposition est rendue (`Pending`) et la carte dit pourquoi (décision 5). Tests `A_locked_file_is_never_written_and_needs_no_reading_to_know_it` (ouverture et envoi) et `When_the_plan_is_open_in_word_nothing_is_written_and_approve_comes_back_with_the_reason`.

**`--race` rendu fiable avant la preuve.** La première version attendait un temps fixe puis envoyait, même si la modification n'était pas encore arrivée dans SharePoint : elle aurait conclu à tort à une fenêtre. La commande surveille maintenant la version et n'envoie qu'après l'avoir vue changer. Sans changement, elle supprime la session et n'envoie rien (test `Write_check_race_uploads_only_after_a_save_is_seen_and_gives_up_without_one`).

Après la preuve, vous avez retiré « race test » du plan ; `plan-check` lit de nouveau 2 lignes. Le rôle reste `write` pour P8d.

## Ce qui reste à prouver sur le tenant
| Question | Preuve |
|---|---|
| ~~Les clics `Action.Execute` arrivent-ils par le Socket Mode ? `replyChain` est-il présent ?~~ | ✅ P8b : oui et oui ; mais **sans** `team.aadGroupId` (corrigé) |
| ~~`isEnabled=false` est-il respecté par Teams ?~~ | ✅ P8b |
| ~~La carte est-elle acceptée comme clôture du plan de progression ?~~ | ✅ P8b |
| ~~`UpdateActivity` avec l'identifiant du canal remplace-t-il la carte pour tout le monde ?~~ | ✅ P8b (fil neuf, carte fermée après modification d'un message) |
| ~~`createUploadSession` fonctionne-t-il avec `Files.SelectedOperations.Selected` rôle `write` ? Le voisin est-il refusé ? `412` sur version périmée ?~~ | ✅ P8c : oui, `404`, oui |
| ~~L'historique des versions est-il lisible avec ce droit ?~~ | ✅ P8c : oui, déjà avec `read` |
| ~~La fenêtre entre session et envoi existe-t-elle ?~~ | ✅ P8c, en partie : Word → `423`, autre session → `409` ; envoi simple non mesuré (décision 7) |
| Une approbation écrit une fois ; une modification manuelle entre-temps donne « The plan changed » ; plan ouvert dans Word → « … open for editing … » puis nouvel Approve ; la version précédente se restaure | P8d |
