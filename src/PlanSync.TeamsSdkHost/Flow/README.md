# Flow (hôte) : le chef d'orchestre

**Rôle :** enchaîner les modules dans l'**ordre sûr**. C'est le seul endroit qui connaît à la fois `Context`, `Decisions`, `Approval` et les interfaces de document / transport. Les modules, eux, ne se connaissent pas entre eux.

| Fichier | Rôle |
|---|---|
| `ThreadDecisionFlow.cs` | **Message → proposition.** Périmètre → déclencheur → lecture du fil → lecture du plan → extraction → vérification → invalidation des propositions périmées → décision (conflit : abstention ; aucune différence : silence) → dédoublonnage → relecture du fil avant de parler → publication **dans le même fil**. Depuis P7, sur une mention, les trois étapes de progression accompagnent ce travail (`DecisionProgress`, module Progress) et la réponse clôt le plan. Depuis P8, la réponse est la **carte** de proposition ; son identifiant de message est enregistré pour vérifier les clics. |
| `ApprovalFlow.cs` | **Clic Approve → écriture**, en deux temps. `Claim` (dans le tour, sans Graph ni modèle) : vérification du clic → écritures activées ? → réservation atomique. `ApplyAsync` (en arrière-plan) : carte « Applying » → **revérification complète** (plan, fil, révisions, nouvelle extraction) → écriture gardée par la version → carte « Approved » et « Launch plan updated. ». Rien écrit (prouvé) → Approve revient ; issue inconnue → jamais réessayée. Aucun point d'entrée pour une réaction ou un texte. |
| `ReviewFlow.cs` | **Clic Review → revue dans le fil** (P8), une fois par proposition. Ne lit ni n'écrit le plan ; relit le fil et ferme la proposition si un message-preuve a changé. |
| `CardActionRunner.cs` | **Le tour d'un clic** (P8) : liste autorisée → `Claim` ou demande de revue → mise en file du travail dans la file **du fil** → texte de la réponse privée. File pleine → réservation rendue. Résultat de chaque clic (`CardRun`), sans contenu ; l'approbateur n'apparaît que par un tag (`ThreadTags.OfPerson`). |
| `ThreadAnalysisStep.cs` | Étape partagée : lire la fenêtre autorisée, extraire (auteurs pseudonymisés, libellés seulement), vérifier. Utilisée par les trois flux. |
| `FlowResults.cs` | Le résultat de chaque flux, avec sa **raison** (des codes, jamais de contenu) pour tester et mesurer sans lire les journaux. `FlowOutcome` : `Silent`, `Abstain`, `Proposal`, `Invalidate`. `ApprovalOutcome` : `Written`, `Refused`, `WritesDisabled`, `Invalidated`, `NotVerifiable`, `Locked` (plan ouvert dans Word, depuis P8c), `Uncertain`. `ReviewOutcome` : `Posted`, `Refused`, `AlreadyRequested`, `Invalidated`, `NotVerifiable`. Depuis P7 : la raison `StoppedByUser` et la fin de l'indicateur (`Progress`). |
| `ThreadWorkQueue.cs` | **Un traitement à la fois par fil** (P5) : les travaux d'un fil passent un par un, dans l'ordre ; les fils avancent en parallèle ; `Enqueue` rend la main tout de suite pour que le handler acquitte l'Activity. Limite d'attente par fil, arrêt propre. La coalescence viendra en P9. |
| `ThreadDecisionRunner.cs` | **Le pilote** (P6) : dans le tour, liste autorisée → déclencheur → plan de progression créé depuis le contexte du tour (P7) → mise en file ; en arrière-plan, `ThreadDecisionFlow` pour **ce** fil. Compteurs et résultat de chaque traitement (`PilotRun`), sans contenu. |
| `ThreadTags.cs` | Le tag d'un fil : 6 caractères hexadécimaux tirés d'un SHA-256 de sa clé, pour distinguer les fils dans les journaux sans montrer leurs identifiants. Même principe pour une personne (`OfPerson`, P8). |
| `ThreadReadCheck.cs` | Vérification de P4 (profil `PlanSync-RscCheck`) : liste autorisée → mention → lecture du fil par Graph → réponse avec des comptes. |
| `ThreadReplyCheck.cs` | Vérification de P5 (profil `PlanSync-ThreadCheck`) : liste autorisée → mention → mise en file → réponse **différée** sous la racine → vérification de sa place par Graph. |

Principe : **la réponse par défaut, à chaque étape, est le silence.** On ne parle que pour une différence vérifiée et sourcée.

`ThreadDecisionFlow` est **branché** à Teams depuis P6 (profils `PlanSync-Socket` et `PlanSync-LiveModel`). `ApprovalFlow`, `ReviewFlow` et `CardActionRunner` sont branchés depuis P8a (`CardActionHandler`), prouvés hors ligne ; les preuves sur le tenant suivent (ADR 0012). Sans le profil `PlanSync-Write`, Approve répond « Approve is unavailable… » et n'écrit rien.

Espace de noms : `PlanSync.TeamsSdkHost.Flow` (hôte, donc autorisé à utiliser tous les modules).
