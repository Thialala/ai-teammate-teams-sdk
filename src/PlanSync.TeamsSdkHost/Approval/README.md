# Module Approval

**Rôle :** mémoriser les propositions et garantir qu'**une proposition n'écrit qu'une fois, et seulement sur le clic d'un approbateur nommé**.

**Ne fait jamais :** accepter un message, une réaction ou un nom affiché comme approbation. Seul un clic authentifié, identifié par son **identifiant d'objet Entra**, dans le **bon fil**, compte.

| Fichier | Rôle |
|---|---|
| `ProposalStore.cs` | Magasin **en mémoire**, tout l'état sous un seul verrou. Enregistrement avec dédoublonnage (`TryCreate`), réservation atomique `Pending → Applying` (`TryClaim`), `MarkApplied`, `Release`, `Invalidate` (propriétaire de la réservation) et `InvalidatePending` (événements du fil : n'agit **jamais** sur une proposition déjà réservée), expiration paresseuse. |
| `ClickVerifier.cs` | Décide si un clic est autorisé : fil → approbateur nommé → état. **L'autorisation est vérifiée avant l'état** : un non-approbateur n'apprend rien sur la proposition. |
| `ProposalText.cs` | Texte de l'annonce et des lignes de changement, construit depuis des données déjà vérifiées. (La carte Adaptive Card arrive en P8.) |

Règles clés :
- une proposition **enregistre** la version du document et les révisions des messages-preuves ;
- une même proposition dans un même fil n'est faite **qu'une fois** ; une proposition différente **remplace** la précédente ;
- après une écriture, toute autre proposition en attente sur le même fichier devient périmée ;
- 64 clics simultanés → exactement **un** gagnant.

État **en mémoire et jetable** : après redémarrage, toute proposition est inconnue donc **inoffensive** (échec sûr documenté, ADR 0003 et 0006).

| Phase | État |
|---|---|
| P2 | ✅ Magasin, vérification de clic, textes. |
| P8 | Carte Adaptive, mise à jour de carte, refus privés. |

Dépend de : `Contracts` seulement. N'utilise jamais un autre module ni aucun SDK (vérifié par `ArchitectureTests`).
