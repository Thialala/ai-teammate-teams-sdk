# ADR 0005 — Écriture du fichier Word : accès, protection et concurrence

**Statut :** accepté comme **garde-fou** (P1). **Mis en œuvre hors ligne en P8a** (ADR 0012 : session d'envoi avec `If-Match`, relecture en cas d'issue incertaine, commande `write-check` pour les trois preuves de la décision 2). **Preuves de la décision 2 faites sur le tenant en P8c** (14-15/12/2026, ADR 0012 « Preuve réelle »), sur le fichier synthétique du pilote : (a) `Replaced`, une version de plus ; (b) voisin refusé `404` ; (c) version périmée refusée `412` par le service ; une personne qui modifie le plan dans Word pendant l'écriture fait refuser l'envoi (`423`) ; une seconde session d'envoi est refusée (`409`). Un fichier **verrouillé** (décision 4) n'est jamais écrit. Ce verrou est passager (Word ouvert) : la proposition reste en attente et un approbateur peut cliquer à nouveau, sans que la protection soit affaiblie. L'écriture de bout en bout depuis Teams reste à prouver (P8d).

## Constat documentaire (Microsoft Graph, vérifié le 12/12/2026)
- La page « Upload small files » (`PUT /content`) liste, en mode application, `Files.ReadWrite.All` (puis `Sites.ReadWrite.All`). La page `createUploadSession` liste `Sites.ReadWrite.All`. **`Files.SelectedOperations.Selected` n'est listée sur aucune des deux.** La page « selected permissions » indique qu'elle se comporte comme `Files.ReadWrite.All` mais pour un seul fichier : plausible, non garanti pour ces opérations.
- Remplacer le contenu d'un fichier protégé par une **étiquette de sensibilité** n'est **pas pris en charge** en mode application.
- `If-Match` (échec 412 si l'eTag a changé) est documenté pour `createUploadSession`, **pas** pour le `PUT` simple.

## Décision
1. **Proposition seule par défaut.** `PlanSync:WritesEnabled=false`. Tant que l'écriture n'est pas démontrée, `Approve` est désactivé et la raison est affichée.
2. L'écriture n'est activée qu'après trois preuves sur une **copie synthétique** : (a) le jeton portant `Files.SelectedOperations.Selected` avec rôle `write` modifie le fichier ; (b) un fichier voisin du même dossier est refusé ; (c) une édition concurrente entre lecture et remplacement est détectée côté service (candidat : `createUploadSession` avec `if-match`).
3. **Aucun droit `.All` ni `Sites.ReadWrite.All`** pour contourner un refus : on reste en proposition seule et on le dit.
4. Fichier protégé, verrouillé, accès retiré ou garantie de concurrence absente : proposition seule, sans affaiblir la protection ni changer de mode d'identité automatiquement. Un jeton délégué serait une **nouvelle décision d'architecture**, jamais une bascule silencieuse.
5. Écriture tout-ou-rien : seules les cellules de valeur approuvées changent, en **une** révision. En cas de résultat incertain, relire le fichier et l'historique des versions avant toute action ; jamais de nouvel envoi à l'aveugle. Un échec de mise à jour de la carte Teams ne provoque jamais une seconde écriture Word.
6. Retour arrière : restauration de la version précédente depuis l'historique SharePoint par un humain (à confirmer activé en P6). L'agent ne supprime ni ne restaure rien.

## Conséquences
- Le grant `write` sur le fichier **rompt l'héritage** des permissions de ce fichier : il est décrit à l'avance et soumis à votre approbation explicite.
- Un résultat « proposition seule » est un résultat valide du pilote, rapporté comme tel dans `results/`, jamais comme une validation de l'écriture.
