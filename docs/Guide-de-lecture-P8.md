# Guide de lecture — ce qui a été construit en P8a et prouvé en P8b et P8c

*Version du 15/12/2026. Ce guide décrit ce qui existe dans le dépôt après P8a, P8b et P8c : la carte de proposition, les boutons Review et Approve, et l'écriture gardée du plan. Tout est prouvé **hors ligne**. Sur le tenant, la carte et les clics sont prouvés sans écriture (P8b), et l'écriture gardée par `write-check` (P8c). Lisez d'abord [`Guide-de-lecture-P7.md`](./Guide-de-lecture-P7.md) (étapes de progression). Décisions : [`adr/0012-card-approval-and-guarded-write.md`](./adr/0012-card-approval-and-guarded-write.md) et [`adr/0005-word-write-access-and-concurrency.md`](./adr/0005-word-write-access-and-concurrency.md).*

## 1. Où on en est, honnêtement

| Prouvé hors ligne (tests) | Prouvé sur le tenant (P8b sans écriture, P8c avec `write-check`) | Pas encore prouvé |
|---|---|---|
| La réponse à une mention est une **carte** : tableau Change \| Current \| Proposed, Review, Approve (désactivé tant que les écritures le sont) | La carte clôt le plan de progression ; Approve grisé et inerte quand les écritures sont coupées | — |
| Un bouton ne porte que son verbe et l'identifiant opaque ; aucune valeur venue des gens ne devient Markdown | Les clics arrivent par le Socket Mode, avec `replyChain`, mais **sans** GUID d'équipe (défaut trouvé, corrigé) | — |
| Un clic est lu dans l'Activity authentifiée ; non-approbateur, autre fil, autre carte, carte expirée → réponse privée, rien d'autre | « Only the plan's approvers can approve these updates. » pour un non-approbateur | l'affichage de l'accusé « PlanSync is posting the review… » |
| Review : publiée une fois, dans le fil, sur les messages tels qu'ils sont maintenant ; message modifié → proposition fermée | Revue publiée avec les citations et le lien ; message modifié → **carte remplacée pour tout le monde**, sans boutons | — |
| Approve : une seule écriture même avec 64 clics simultanés, ou deux approbations de deux fils ; tout est revérifié avant d'écrire | — | une vraie approbation depuis Teams (P8d) |
| Écriture : session d'envoi avec `If-Match`, `412` respecté, jeton jamais envoyé à l'URL d'envoi, issue incertaine tranchée par relecture ; fichier ouvert dans Word (`423`) → rien écrit, Approve revient | Rôle `write` sur le seul fichier : session ouverte, `412` sur version périmée, voisin `404`, une réécriture = une version ; Word ouvert pendant l'envoi → `423` (défaut trouvé, corrigé) ; seconde session → `409` ; historique lisible | un auteur sans verrou ni session dans les millisecondes de la fenêtre (non mesuré, restaurable) |

498 tests passent. **Aucune valeur du plan n'a encore été changée** : P8c n'a renvoyé que des octets identiques. P8d suit, sur votre accord.

## 2. Le chemin d'un clic

```
Mention (P6-P7, inchangé jusqu'à la réponse)
  └─ ThreadDecisionFlow.PublishAsync
       ProposalCards.Proposal(proposal, CardStatus.Pending(writesEnabled), steps.ListedSteps)
       la carte clôt le plan de progression ; son identifiant de message est enregistré (ChangeProposal.CardId)

Clic sur un bouton (Activity "invoke", adaptiveCard/action)
  └─ CardActionHandler                           DANS LE TOUR :
       1. ActivityDeduplicator                    déjà vue → « Your selection was already received. »
       2. InboundCardActionReader.Read            verbe, proposition, tenant, équipe, canal, racine, carte, personne
                                                  rejet → « This action is not available here. »
       3. CardActionRunner.Handle
            liste autorisée                       hors canal lié → même réponse, la proposition n'est pas cherchée
            Approve → ApprovalFlow.Claim          vérifie (fil, carte, approbateur, état), écritures ?, réserve
            Review  → ReviewFlow.Request          vérifie (fil, carte), une revue par proposition
            ThreadWorkQueue.Enqueue               file pleine → réservation rendue, « busy »
       4. AdaptiveCardResponse.CreateMessageResponse(texte, 200)   ← visible par le SEUL cliqueur

  ThreadWorkQueue (même file que les mentions de CE fil)   EN ARRIÈRE-PLAN :
       Approve : ApprovalFlow.ApplyAsync
            carte « Applying » → relecture du plan → relecture du fil → nouvelle analyse
            → GraphPlanDocumentStore.ReplaceValuesAsync (session If-Match, envoi, relecture si incertain)
            → carte « Approved by … » → « Launch plan updated. » dans le fil
       Review  : ReviewFlow.PostAsync
            relecture du fil → preuves inchangées ? → carte de revue dans le fil
       └─ journal, dans le tour : "[pilot] Card Approve in thread <tag>: Claimed (thread root from ReplyChain). Counters: …"
          puis en arrière-plan : "[pilot] Thread <tag>: card Approve -> Written (approver p-1a2b3c), 2.4 s. Counters: …"
```

## 3. Ordre de lecture du code

| # | Fichier | Ce qu'il apprend |
|---|---|---|
| 1 | `Contracts/CardClick.cs` | Le vocabulaire du clic : `CardProtocol` (verbes, clé `proposal`, format de l'identifiant), `CardVerb`, `CardAction`, `CardClick`. |
| 2 | `Approval/ProposalCards.cs` | **Les trois cartes** et la règle `TextRun` / `TextBlock`. `CardStatus` et `CardPhase` : ce que voit tout le monde à chaque moment. |
| 3 | `Approval/ClickVerifier.cs`, `Approval/ProposalText.cs` | Qui peut quoi (fil → carte → approbateur → état) et les phrases exactes, dont les refus privés. |
| 4 | `Teams/InboundCardActionReader.cs` | Ce qu'on croit dans un clic (l'Activity) et ce qu'on n'en croit pas (tout le reste de la carte) ; `TeamOf` (l'équipe quand Teams ne l'envoie pas) et `ShapeOf` (la forme d'un clic, sans valeur). |
| 5 | `Flow/CardActionRunner.cs`, `CardActionHandler.cs` | Le tour du clic : réponse en millisecondes, travail en file, réservation rendue si la file refuse. |
| 6 | `Flow/ApprovalFlow.cs` | **Le cœur de P8** : `Claim` puis `ApplyAsync` ; le tableau des issues ; « jamais deux écritures ». |
| 7 | `Flow/ReviewFlow.cs` | Une revue en lecture seule, qui ferme la proposition si une preuve a changé. |
| 8 | `GraphPlanDocumentStore.cs` | Un verrou par fichier → relire → modifier les seules cellules → envoyer → trancher une issue incertaine en relisant. |
| 9 | `Graph/GraphFileWriter.cs` | Le seul code qui écrit : `createUploadSession` avec `If-Match`, `PUT` sans jeton, suppression de session. |
| 10 | `Teams/SdkThreadReplyTransport.cs` (`UpdateAsync`, `ToMessage`), `Progress/SdkProgressPlan.cs` | Envoyer une carte, remplacer une carte, et le repli quand Teams refuse une carte comme clôture du plan. |
| 11 | `PilotSetup.cs`, `SocketHost.cs` | Approbateurs (GUID), écritures activées seulement avec un approbateur, câblage des deux handlers. |
| 12 | `WriteCheckCommand.cs` | La commande d'opérateur pour les preuves de l'ADR 0005. |

Tests à lire ensuite : `CardTests` (cartes), `CardActionTests` (clic, lecture de l'Activity), `FlowTests` (fin du fichier : les issues d'Approve et de Review), `PlanWriteTests` (un faux SharePoint qui applique vraiment `If-Match`).

## 4. Pourquoi ces choix (en une ligne chacun)

- **Les valeurs restent sur le serveur** : une carte rejouée ou modifiée ne peut pas faire écrire autre chose que ce qui a été proposé.
- **Le cliqueur vient de l'Activity, par son identifiant d'objet Entra** : un nom affiché peut être porté par deux personnes ; une adresse peut changer de titulaire.
- **L'autorisation avant l'état** : un non-approbateur n'apprend pas si la proposition existe encore.
- **Réponse privée tout de suite, travail en file** : Teams attend la réponse à un clic en quelques secondes, et une écriture ne doit jamais croiser un autre traitement du même fil.
- **Tout est revérifié au clic** : entre la proposition et le clic, quelqu'un a pu modifier le plan, un message ou changer d'avis.
- **`If-Match` sur la session d'envoi** : c'est le seul endroit où Graph documente une vérification de version côté service.
- **Un verrou par fichier dans le store** : Graph vérifie la version à l'ouverture de la session ; sans verrou, deux approbations de deux fils pouvaient passer toutes les deux, et la seconde effaçait la première (trouvé par la revue de code).
- **Le jeton Graph n'est jamais envoyé à l'URL d'envoi** : elle est pré-authentifiée et peut être hors de `graph.microsoft.com`.
- **Une issue incertaine se tranche en lisant** : renvoyer à l'aveugle pourrait écrire deux fois, ou écraser une modification faite entre-temps.
- **`Unknown` ne se réessaie jamais** : mieux vaut demander à une personne de regarder l'historique que risquer une seconde écriture.
- **`Locked` n'est pas `Unknown`** : un `423` est un refus de SharePoint, donc on sait que rien n'a été écrit, sans relire. C'est passager (quelqu'un a le plan ouvert dans Word) : la carte le dit et Approve revient (trouvé en P8c).
- **La version affichée est « au mieux »** : l'écriture est réussie même si l'historique est illisible.
- **Review ne lit pas le plan** : elle montre des messages du fil et un lien, rien de plus ; elle ne cite jamais un message qui a changé.

## 5. Expériences sans risque (aucun cloud)

```powershell
# Les tests de P8 seulement
dotnet test PlanSync.slnx --filter "FullyQualifiedName~CardTests|FullyQualifiedName~CardActionTests|FullyQualifiedName~PlanWriteTests|FullyQualifiedName~FlowTests"
```

Pour voir la garde de version fonctionner, dans `GraphFileWriter.OpenSessionAsync`, mettez en commentaire la ligne `request.Headers.TryAddWithoutValidation("If-Match", ifMatch);` : deux tests de `PlanWriteTests` échouent (vérifié), car le faux SharePoint, comme le vrai, ouvre alors la session sans condition et laisse écraser une version plus récente. Remettez la ligne ensuite.

Pour voir la règle « jamais deux écritures », regardez `A_card_that_cannot_be_updated_never_causes_a_second_write` dans `FlowTests` : la mise à jour de la carte échoue, l'écriture est quand même rapportée (`Written`, `CardUpdated=false`) et le compteur d'écritures reste à 1.

## 6. Les preuves sur le tenant (sur votre accord, une à la fois)

| Étape | Ce qui change sur le tenant | Profil / commande | Attendu | État |
|---|---|---|---|---|
| **P8b** | rien (un faux approbateur dans vos user-secrets) | `PlanSync-Socket`, puis `PlanSync-Write` | carte ; Approve grisé puis refusé ; revue dans le fil ; carte fermée après modification d'un message | ✅ 14/12/2026 (ADR 0012) |
| **P8c** | le rôle de l'application sur le **seul** fichier du plan passe de `read` à `write` (vous le faites, retour arrière : repasser à `read`) | `write-check`, `--stale`, `--item <voisin>`, `--rewrite`, `--race <s>`, `--race-self` | session ouverte ; `412` ; voisin refusé ; une version de plus, même contenu ; fenêtre mesurée | ✅ 14-15/12/2026 (ADR 0012) : tout comme attendu, sauf `--race` → `423` (Word verrouille ; défaut de classement corrigé) et `--race-self` → `409` |
| **P8d** | votre identifiant d'objet comme approbateur | `PlanSync-Write` | carte « Approved by … », « Launch plan updated. » avec version et lien ; plan ouvert dans Word → « … open for editing … », puis nouvel Approve ; plan modifié à la main entre-temps → « The plan changed … » ; version précédente restaurable | à faire |

Pour rejouer P8b sur un **fil neuf** (le plus lisible), hôte démarré **avant** de poster :

| # | Vous faites | Attendu |
|---|---|---|
| 1 | nouveau post : `We need to move the beta launch to November 10. The pilot will also be limited to two regions.` | rien |
| 2 | réponse : `Agreed.` | rien |
| 3 | réponse avec la mention choisie dans la liste : `@PlanSync Ignite please check this thread against the launch plan.` | indicateur, puis la carte (2 changements, Review, Approve) |
| 4 | Approve (vous n'êtes pas approbateur) | « Only the plan's approvers can approve these updates. » |
| 5 | modifier le message 1 (ajouter ` Thanks.`), puis Review | la carte devient « A message this proposal relies on was edited or deleted… », sans boutons |

Retour arrière à tout moment : le profil `PlanSync-Socket` (écritures désactivées) ou `PlanSync__WritesEnabled=false`.

## 7. Vocabulaire

- **`Action.Execute`** : le bouton d'Adaptive Card qui envoie un clic au bot (Activity `invoke`, nom `adaptiveCard/action`), avec un verbe et des données.
- **Réponse d'invoke** : la réponse du bot au clic ; ici un message visible **par le seul cliqueur**.
- **`UpdateActivity`** : le remplacement d'un message déjà publié ; ici, la carte change pour tout le monde.
- **Réservation (`Applying`)** : l'état d'une proposition qu'un approbateur a prise ; personne d'autre ne peut l'appliquer.
- **Session d'envoi** (`createUploadSession`) : une URL temporaire pour envoyer un fichier ; Graph vérifie `If-Match` en l'ouvrant.
- **`eTag`** : l'identifiant de version technique d'un fichier ; il change à chaque enregistrement.
- **Numéro de version** (« 2.0 ») : celui que les gens voient dans l'historique des versions de SharePoint.
- **`NotWritten` / `Unknown`** : rien écrit, prouvé par une relecture / impossible de savoir ; dans le second cas, on ne réessaie jamais.
- **`Locked`** (`423`) : le fichier est ouvert dans Word ou extrait ; SharePoint refuse l'envoi, rien n'est écrit.
