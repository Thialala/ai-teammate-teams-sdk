# results : résultats mesurés

Ce dossier reçoit une ligne **par cas, par essai et par mode d'exécution** (mêmes 18 colonnes que `benchmark/results.csv`, qui reste, lui, **immuable** et entièrement `NOT_RUN`) :

- références de preuve (identifiants de messages, jamais leur contenu) ;
- durées : installation, premier indicateur visible, délai jusqu'à la carte, délai approbation → confirmation ;
- appels Graph et modèle, jetons, coût estimé du modèle, écritures, approbations manuelles ;
- démarrage **à froid** ou **à chaud** ; mesures observées séparées des estimations de production.

Statuts : `PASS`, `DEGRADED`, `FAIL`, `BLOCKED`, `NOT_RUN`. Aucune écriture n'est comptée comme réussie sans nouvelle version vérifiée du document. Ni contenu de message, ni valeur du plan, ni jeton dans ces fichiers.

## Fichiers présents

### `offline-results.csv` (P2)

**220 lignes, toutes `PASS`** : 17 cas « message » × 5 essais × 2 démarrages (passif, mention seule) + 10 scénarios × 5 essais. Généré par `OfflineBenchmarkTests` (voir `README.md` à la racine pour la commande).

Comment le lire, et ce qu'il **ne prouve pas** :

| Colonne | Valeur dans ce fichier | Pourquoi |
|---|---|---|
| `execution_mode` | `offline` | Aucun cloud, aucun tenant. |
| `start_type` | `n/a` | Un démarrage à froid / à chaud n'a de sens qu'avec un vrai hôte. |
| `*_ms` | vides | Un test en processus n'a pas de réseau : toute durée serait une fausse mesure. |
| `graph_calls` | comptés sur le **faux** lecteur | Prouve « 0 lecture hors périmètre », pas la latence réelle de Graph. |
| `model_calls`, jetons, coût | `0` | L'extracteur de test est à **règles** : il n'appelle aucun modèle. |
| `notes` | `trigger=…;extractor=rule-based;extractions=N` | Rappelle que l'extracteur est une contrefaçon de test. |

> ⚠️ **Ce résultat valide la chaîne, pas la qualité d'un modèle.** L'extracteur à règles est façonné sur les cas de recette : un `PASS` ici ne dit rien sur ce qu'un vrai modèle ferait. Les modes `live-model`, `T-*`, `W-authorized-click-once`, `W-protected-file` et `W-revoked-access` restent `NOT_RUN` (accord explicite requis : modèle, tenant).
