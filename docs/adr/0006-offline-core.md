# ADR 0006 — Cœur métier hors ligne (P2)

**Statut :** accepté (P2). Prouvé **hors ligne** seulement : aucun appel Teams, Graph, Azure ni modèle réel n'a eu lieu. Ce qui reste à prouver est listé en bas.

## Contexte
P2 construit tout ce qui ne dépend pas d'un tenant : lecture et écriture du Word, fenêtre d'un fil, extraction, vérification, propositions, approbation. Le critère d'acceptation est la recette hors ligne de `benchmark/cases.json` : **27 cas** (17 cas « message », 10 scénarios), 5 essais chacun.

## Décisions

1. **Le modèle propose, C# vérifie.** Le modèle ne reçoit que les **libellés** des champs et les messages autorisés (auteurs pseudonymisés). Il ne reçoit jamais les valeurs du plan, aucun outil, aucune mémoire. `DecisionAnalyzer` rejette tout candidat dont le champ est inconnu, dont les sources n'existent pas, dont la valeur n'est pas lisible ou **n'apparaît pas littéralement dans une source citée**. Le type du champ (date, nombre, texte) vient du plan, pas du modèle. Aucune année n'est jamais inventée.
2. **Ordre du coût.** Périmètre → déclencheur → (Graph) lecture du fil et du plan → (modèle) extraction. Un message hors périmètre coûte 0 Graph et 0 modèle. La réponse par défaut, à chaque étape, est le **silence**.
3. **Abstention plutôt que supposition.** Fenêtre incomplète, ordre ambigu, plan illisible, extraction en échec, deux valeurs explicites contradictoires : on ne dit rien.
4. **Preuve = messages qui contiennent la valeur.** `SourceMessageIds` ne contient que les messages qui énoncent la valeur ; un « Agreed » est une *confirmation*, citée à part. La proposition mémorise la **version du document** et la **révision** de chaque message-preuve.
5. **Une proposition par ensemble de changements.** Clé canonique (valeurs + version du plan, indépendante de l'ordre et des preuves) : la même décision n'est pas reproposée ; une différente remplace l'ancienne. Un déclencheur **passif** ne repropose pas une décision dont les sources ont déjà servi ; une **mention** le peut.
6. **Relecture avant de parler.** Le fil est relu juste avant la publication ; s'il a bougé, on invalide et on se tait.
7. **Double vérification à l'approbation** (`ApprovalFlow`) : (a) le clic (fil, approbateur nommé par identifiant d'objet Entra, état) — l'autorisation avant l'état, pour ne rien révéler à un non-approbateur ; (b) `WritesEnabled` ; (c) réservation atomique `Pending → Applying` (un seul gagnant, y compris à 64 clics simultanés) ; (d) **revérification complète** : plan inchangé (version et valeurs actuelles), preuves inchangées, **nouvelle extraction** (retrait, conflit, ensemble de changements différent → invalidation) ; (e) écriture avec garde de version **côté service**. Aucune réaction ni aucun texte n'est un point d'entrée d'approbation (vérifié par réflexion).
8. **Échecs sûrs.** Avant l'écriture, une erreur relâche la réservation (l'approbateur peut recliquer). Une fois l'écriture commencée, la proposition reste « en cours » et n'est **jamais rejouée à l'aveugle**. Un échec de confirmation dans le fil ne provoque jamais une seconde écriture. Si la racine du fil est supprimée, la preuve a disparu : invalidation.
9. **État en mémoire, jetable.** `ProposalStore` : un verrou, expiration paresseuse (24 h par défaut). Un redémarrage rend les cartes **inertes** (`UnknownProposal`) : échec sûr, jamais une écriture (ADR 0003).
10. **Écriture Word tout ou rien.** `PlanTableWriter` vérifie que la valeur actuelle est celle attendue, n'accepte que du texte simple dans un seul paragraphe, garde la mise en forme du premier run, et refuse sinon. Appliquer les modifications inverses restaure le document.
11. **Extracteur à règles, explicitement une contrefaçon.** `RuleBasedExtractor` est déterministe, façonné sur la recette, et sert à valider la **chaîne**. Ce n'est **pas** une mesure de la qualité d'un modèle. Le vrai chemin (`MafDecisionExtractor`, agent MAF sans outil + `IChatClient`) est testé avec un faux client ; `FoundryAgentFactory` **refuse** tant que `LiveModelEnabled` est faux.
12. **Orchestration dans l'hôte** (`Flow/`). Les modules ne se connaissent pas ; `Flow/` est le seul à tous les assembler. `ArchitectureTests` confine aussi `Microsoft.Extensions.AI` à `Decisions/` et à l'hôte.

## Conséquences
- 254 tests passent hors ligne ; les 27 cas × 5 essais × démarrages donnent 220 lignes `PASS` (`results/offline-results.csv`, sans contenu ni timing).
- Un test de mutation manuel a confirmé que la suite détecte trois défauts injectés (autorisation du clic retirée, vérification « valeur présente dans une source » retirée, réservation rendue rejouable) ; puis ils ont été annulés.
- Une **revue de code indépendante** (aucun problème sur l'écriture non autorisée / double / périmée, ni sur les fuites entre fils ou de valeurs du plan) a relevé cinq défauts de vérification, corrigés et couverts par des tests :
  1. une année « 0000 » faisait lever une exception pour **tout** le fil (déni de service) : une année n'est lue que si elle ressemble à une année (19xx / 20xx), et une erreur imprévue d'analyse devient une **abstention** ;
  2. un retrait qui ne cite que le message de décision n'annulait pas la décision : le champ est désormais **conflictuel** (silence) ;
  3. un nouvel événement du fil pouvait écraser une proposition en cours d'approbation : un événement de fil n'invalide plus que les propositions `Pending` (`InvalidatePending`) ;
  4. une valeur texte était vérifiée par simple sous-chaîne (« ops » dans « stops ») : correspondance par **mots entiers** ;
  5. « Nov 10 », « Nov 10, 2025 » et « Nov 10, 2026 » pouvaient fusionner selon l'ordre : un énoncé ne rejoint un groupe que s'il correspond à **tous** ses membres (conflit sinon).
  Durcissements : un identifiant de cliqueur vide n'est jamais approbateur ; le contrat de `IPlanDocumentStore.ReplaceValuesAsync` précise qu'un refus doit être **retourné**, pas levé.

## Ce qui n'est PAS prouvé (à ne pas déduire de P2)
- **Qualité d'un vrai modèle** : mode `live-model` non exécuté. La sortie structurée stricte (`minLength`, `maxItems`…) n'est pas vérifiée sur Foundry.
- **Teams / Graph** : conversion `Activity → IncomingMessage`, lecture Graph réelle, RSC, cartes, refus privés, mise à jour de carte : P3 → P8.
- **Écriture Word réelle** : la garde de concurrence côté service n'est prouvée que contre un faux document (ADR 0005 reste d'actualité).
- **Sérialisation par fil** de messages concurrents : à ajouter dans l'hôte (P5 et suivantes) ; les opérations du magasin, elles, sont atomiques.
- **Contrat d'extraction non resserré** : `benchmark/extraction.json` (immuable) ne demande pas qu'un retrait cite le message qui annule ; le C# se protège (abstention), mais un vrai modèle pourrait être plus souvent « conflictuel » que nécessaire. À mesurer en `live-model`.
- Une valeur **texte** est vérifiée comme « mots entiers présents dans une source citée » : nécessaire, pas suffisant (pas de lecture de la négation).
- Le test d'architecture est un **scan de texte**, moins strict qu'un compilateur (ADR 0001).
- Une preuve plus ancienne que la fenêtre (7 jours) au moment de l'approbation provoque une invalidation sûre, pas une erreur.
