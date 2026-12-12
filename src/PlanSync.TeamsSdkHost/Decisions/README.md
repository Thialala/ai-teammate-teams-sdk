# Module Decisions

**Rôle :** extraire des **candidats** de décision depuis le fil autorisé. Un extracteur déterministe (hors ligne, pour les tests) et un extracteur Microsoft Agent Framework (MAF) sur le modèle Foundry, tous deux conformes au contrat `benchmark/extraction.json`. Contient aussi la comparaison typée en C# (nombres, dates, texte) qui produit les `PlanChange`.

**Ne fait jamais :** lire ou écrire le document ; décider qu'une valeur est égale à une autre ; avoir un outil, un droit d'écriture ou le moindre pouvoir d'autorisation ; recevoir les valeurs du plan (seulement ses libellés).

| Phase | Contenu prévu |
|---|---|
| P2 | `IDecisionExtractor`, extracteur déterministe, extracteur MAF (désactivé par défaut), normalisation, comparaison |

Dépend de : `Contracts`, Microsoft Agent Framework, Foundry (préversion), Azure.Identity. N'utilise jamais un autre module, ni le SDK Teams, ni Open XML (vérifié par `ArchitectureTests`).
