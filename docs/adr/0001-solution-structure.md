# ADR 0001 — Structure de la solution

**Statut :** accepté (P1)

## Contexte
Le prompt impose une solution modulaire (Host, Contracts, Teams, Context, Decisions, PlanDocument, Approval, Progress), autonome, sans projet frère, et testable hors ligne.

## Décision
- Un projet par responsabilité, nommé `PlanSync.Modules.*`, plus `PlanSync.Contracts` et un hôte fin `PlanSync.TeamsSdkHost`.
- **Contracts ne dépend de rien** : c'est le vocabulaire commun. Les modules dépendent de Contracts, jamais les uns des autres.
- Seuls `Teams`, `Progress` et l'hôte dépendent du SDK Teams ; seul `Decisions` dépend de MAF/Foundry ; seul `PlanDocument` dépend d'Open XML. Une mise à jour d'une dépendance reste donc localisée.
- Le **modèle ne reçoit aucun outil** : l'écriture est du code C# déclenché par un clic vérifié, hors de sa portée.
- Les transports (réponse en fil, progression, lecture Graph, accès au fichier) sont des **interfaces dans Contracts** avec des implémentations remplaçables : c'est ce qui permet les tests hors ligne de P2 avec de faux transports, puis les vrais en P3–P8.

## Conséquences
- `dotnet test` suffit pour vérifier la logique métier sans réseau.
- Le test `WorkspaceIsolationTests` interdit toute référence hors du workspace.
- Les propositions sont **en mémoire et jetables** (voir ADR 0003) : on n'ajoute ni base de données ni infrastructure.
