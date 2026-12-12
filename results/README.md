# results : résultats mesurés

Rien n'est mesuré avant P2. Ce dossier recevra, une ligne **par cas, par essai et par mode d'exécution** (même colonnes que `benchmark/results.csv`) :

- références de preuve (identifiants de messages, jamais leur contenu) ;
- durées : installation, premier indicateur visible, délai jusqu'à la carte, délai approbation → confirmation ;
- appels Graph et modèle, jetons, coût estimé du modèle, écritures, approbations manuelles ;
- démarrage **à froid** ou **à chaud** ; mesures observées séparées des estimations de production.

Statuts : `PASS`, `DEGRADED`, `FAIL`, `BLOCKED`, `NOT_RUN`. Aucune écriture n'est comptée comme réussie sans nouvelle version vérifiée du document. Ni contenu de message, ni valeur du plan, ni jeton dans ces fichiers.
