# ADR 0012 — Carte de proposition, Review, Approve et écriture gardée du plan (P8)

**Statut :** accepté pour la partie **hors ligne** (P8a, 491 tests, 14/12/2026). **Rien n'est encore prouvé sur le tenant.** Les preuves suivent, chacune sur votre accord :
- **P8b** : carte, clics et refus privés, écritures **désactivées** ;
- **P8c** : droit `write` sur le seul fichier du plan, puis `write-check` (session, version périmée, fichier voisin, réécriture, course) ;
- **P8d** : approbation de bout en bout.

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
| tenant, équipe (`team.aadGroupId`), canal | `channelData` | absent, ou conversation qui n'est pas un canal |
| racine du fil | `replyChain.id`, sinon `conversation.id` exactement de la forme `{canal};messageid={chiffres}` | absente ou forme inattendue (jamais devinée) |
| message de la carte | `replyToId` | absent |
| personne | `from.aadObjectId` (identifiant d'objet Entra) | absent → le clic est lu, mais ne sera jamais celui d'un approbateur |
| nom | `from.name` | affichage seulement, jamais une autorisation |
| verbe, proposition | `Action.Execute` : `verb`, `data.proposal` | verbe autre que `review` / `approve` exactement ; identifiant mal formé |

Le journal indique d'où vient la racine (`thread root from ReplyChain` ou `ConversationId`) : la preuve P8b dira laquelle Teams envoie.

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
| fichier protégé, verrouillé, droit retiré (`Refused`) | invalidée (`WriteRefused`) | « The launch plan could not be updated: … » | non |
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
   - `POST /drives/{drive}/items/{item}/createUploadSession` avec `If-Match: {eTag de la proposition}` et `conflictBehavior=replace` ; `412` → `PreconditionFailed` ;
   - `PUT` des octets en **un** morceau vers l'`uploadUrl`, **sans** jeton Graph (URL pré-authentifiée, `https` obligatoire, redirection non suivie) ;
   - `200`/`201` avec `eTag` → `Replaced` ; `409`/`412` → rien écrit ; autre statut, coupure réseau, délai dépassé → **incertain** ;
   - session supprimée (au mieux) si l'envoi n'a pas abouti.
4. une issue **incertaine** est tranchée par une **relecture**, jamais par un nouvel envoi :
   - même version qu'avant → `NotWritten` ;
   - chaque cellule modifiée contient sa nouvelle valeur → `Written` ;
   - sinon, ou relecture impossible → `Unknown`.
5. après `Written`, le numéro de version que les gens voient (« 2.0 ») est lu dans l'historique (`versions`, plus haut `majeur.mineur`). C'est **au mieux** : historique illisible → l'écriture reste réussie, sans numéro.

**Fenêtre résiduelle, dite honnêtement.** La documentation garantit la vérification de version à l'**ouverture** de la session, pas à l'arrivée des octets. Entre les deux, PlanSync attend quelques millisecondes (la session est ouverte juste avant l'envoi), et le verrou par fichier ferme cette fenêtre pour les écritures de PlanSync lui-même. Reste une personne qui enregistrerait exactement dans cet intervalle : son enregistrement pourrait être remplacé ; il resterait dans l'historique des versions, restaurable par un humain (ADR 0005, décision 6). `write-check --race` mesure ce comportement en P8c ; le résultat sera écrit ici.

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
| `write-check --race <s>` | ouvre la session, attend que vous enregistriez une modification jetable, puis envoie | `window-exists` ou `guarded-at-upload` | oui |

## Conséquences
- Le droit `write` sur le fichier est un **changement de permission sur le tenant** (P8c) : il ne se fait que sur votre accord, sur le seul fichier du plan, avec retour arrière (repasser le rôle à `read`).
- Les propositions restent **en mémoire** : après un redémarrage, toute carte devient inerte (« This proposal expired… »). C'est voulu (ADR 0003).
- Une issue `Unknown` demande une vérification humaine de l'historique ; c'est le prix de la règle « jamais deux écritures ».
- Le nom affiché sur la carte vient de Teams au moment du clic ; seul l'identifiant d'objet a servi à autoriser.

## Ce qui reste à prouver sur le tenant
| Question | Preuve |
|---|---|
| Les clics `Action.Execute` arrivent-ils par le Socket Mode ? `replyChain` est-il présent ? | P8b, journal `thread root from …` |
| `isEnabled=false` est-il respecté par Teams ? | P8b, capture |
| La carte est-elle acceptée comme clôture du plan de progression ? | P8b |
| `UpdateActivity` avec l'identifiant du canal remplace-t-il la carte pour tout le monde ? | P8b (Review et refus), P8d (Approve) |
| `createUploadSession` fonctionne-t-il avec `Files.SelectedOperations.Selected` rôle `write` ? Le voisin est-il refusé ? `412` sur version périmée ? | P8c, `write-check` |
| L'historique des versions est-il lisible avec ce droit ? | P8c |
| La fenêtre entre session et envoi existe-t-elle ? | P8c, `write-check --race` |
| Une approbation écrit une fois ; une modification manuelle entre-temps donne « The plan changed » ; la version précédente se restaure | P8d |
