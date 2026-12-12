# benchmark : données de référence

Ces fichiers définissent la recette (guide §10). Ils sont **immuables** : un test ou une campagne ne les modifie jamais. Les résultats mesurés vont dans `results/`.

| Fichier | Rôle |
|---|---|
| `fixtures/Launch-plan.docx` | Plan Word **synthétique** : tableau `Field \| Value` avec `Beta launch = November 3` et `Pilot regions = 3`, plus des paragraphes qui ne doivent jamais bouger. Produit une fois par `LaunchPlanDocxBuilder` (`tests/PlanSync.Tests/Support/`), le même qui fabrique les variantes des tests. |
| `cases.json` | Tous les cas d'acceptation : messages des fils, résultat attendu en mode passif et en mode mention seule, scénarios d'approbation et de document. Chaque cas indique sa couche (`extraction`, `policy`, `approval`, `extraction+approval`, `document`, `teams`) et les modes d'exécution où il s'applique. |
| `extraction.json` | **Contrat de modèle unique** : instructions, schéma de sortie et paramètres. Identique pour tous les essais. Le déploiement et la version du modèle seront figés dans `modelPin` (vide pour l'instant) au premier essai réel autorisé. |
| `results.csv` | Grille de départ : une ligne `NOT_RUN` par cas et par mode d'exécution applicable. |

## Modes d'exécution
`offline` (extracteur déterministe, aucun cloud) · `live-model` (déploiement Foundry réel, uniquement avec votre autorisation) · `teams-proposal-only` · `teams-write`.

## Statuts
`PASS`, `DEGRADED`, `FAIL`, `BLOCKED`, `NOT_RUN`. Un mode dégradé n'est jamais un succès complet ; une proposition seule ne valide pas l'écriture ; une fuite entre fils ou une écriture non autorisée est **disqualifiante**.

## En cas de perte ou de modification accidentelle
Ces fichiers sont versionnés : `git restore benchmark/`. Aucun outil ne les régénère (un test vérifie leur cohérence : `FixtureIntegrityTests`).
