# Module Approval

**Rôle :** propositions, approbateurs, expiration et **unicité de l'écriture** : passage atomique `Pending → Applying`, rejet des doubles livraisons, invalidation des propositions périmées (annulation dans le fil, fichier modifié, source éditée).

**Ne fait jamais :** accepter un message, une réaction ou un nom affiché comme approbation. Seul un clic authentifié d'un approbateur du `PlanBinding` compte.

| Phase | Contenu prévu |
|---|---|
| P2 | Magasin de propositions en mémoire, clés partagées par fil (jamais par expéditeur), dédoublonnage par ensemble de changements canonique |
| P8 | Réservation atomique, vérification du clic, invalidation avant écriture |

État **en mémoire et jetable** : après redémarrage, toute proposition est inconnue donc inoffensive.

Dépend de : `Contracts` seulement. N'utilise jamais un autre module ni aucun SDK (vérifié par `ArchitectureTests`).
