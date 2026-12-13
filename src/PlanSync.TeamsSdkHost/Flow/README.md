# Flow (hôte) : le chef d'orchestre

**Rôle :** enchaîner les modules dans l'**ordre sûr**. C'est le seul endroit qui connaît à la fois `Context`, `Decisions`, `Approval` et les interfaces de document / transport. Les modules, eux, ne se connaissent pas entre eux.

| Fichier | Rôle |
|---|---|
| `ThreadDecisionFlow.cs` | **Message → proposition.** Périmètre → déclencheur → lecture du fil → lecture du plan → extraction → vérification → invalidation des propositions périmées → décision (conflit : abstention ; aucune différence : silence) → dédoublonnage → relecture du fil avant de parler → publication **dans le même fil**. Depuis P7, sur une mention, les trois étapes de progression accompagnent ce travail (`DecisionProgress`, module Progress) et la réponse clôt le plan. |
| `ApprovalFlow.cs` | **Clic → écriture.** Vérification du clic → écritures activées ? → réservation atomique → **revérification complète** (plan, fil, révisions, nouvelle extraction) → écriture avec garde de version côté service → confirmation. Expose seulement `ApproveAsync` et `Review` : aucun point d'entrée pour une réaction ou un texte. |
| `ThreadAnalysisStep.cs` | Étape partagée : lire la fenêtre autorisée, extraire (auteurs pseudonymisés, libellés seulement), vérifier. Utilisée par les deux flux. |
| `FlowResults.cs` | Le résultat de chaque flux, avec sa **raison** (des codes, jamais de contenu) pour tester et mesurer sans lire les journaux. `FlowOutcome` : `Silent`, `Abstain`, `Proposal`, `Invalidate`. `ApprovalOutcome` : `Written`, `Refused`, `WritesDisabled`, `Invalidated`, `NotVerifiable`. Depuis P7 : la raison `StoppedByUser` et la fin de l'indicateur (`Progress`). |
| `ThreadWorkQueue.cs` | **Un traitement à la fois par fil** (P5) : les travaux d'un fil passent un par un, dans l'ordre ; les fils avancent en parallèle ; `Enqueue` rend la main tout de suite pour que le handler acquitte l'Activity. Limite d'attente par fil, arrêt propre. La coalescence viendra en P9. |
| `ThreadDecisionRunner.cs` | **Le pilote** (P6) : dans le tour, liste autorisée → déclencheur → plan de progression créé depuis le contexte du tour (P7) → mise en file ; en arrière-plan, `ThreadDecisionFlow` pour **ce** fil. Compteurs et résultat de chaque traitement (`PilotRun`), sans contenu. |
| `ThreadTags.cs` | Le tag d'un fil : 6 caractères hexadécimaux tirés d'un SHA-256 de sa clé, pour distinguer les fils dans les journaux sans montrer leurs identifiants. |
| `ThreadReadCheck.cs` | Vérification de P4 (profil `PlanSync-RscCheck`) : liste autorisée → mention → lecture du fil par Graph → réponse avec des comptes. |
| `ThreadReplyCheck.cs` | Vérification de P5 (profil `PlanSync-ThreadCheck`) : liste autorisée → mention → mise en file → réponse **différée** sous la racine → vérification de sa place par Graph. |

Principe : **la réponse par défaut, à chaque étape, est le silence.** On ne parle que pour une différence vérifiée et sourcée.

`ThreadDecisionFlow` est **branché** à Teams depuis P6 (profils `PlanSync-Socket` et `PlanSync-LiveModel`), en texte et sans écriture. `ApprovalFlow` le sera en P8 (carte, approbation) ; ses tests le pilotent avec des faux.

Espace de noms : `PlanSync.TeamsSdkHost.Flow` (hôte, donc autorisé à utiliser tous les modules).
