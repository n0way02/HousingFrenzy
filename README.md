# HousingFrenzy

Smart **Housing & Item Shopping List + Auto-Buyer** for Final Fantasy XIV (**Dalamud API 15**), part of the **Frenzy** plugin suite by **n0way02**.

## Features
- **Flexible List Import:** Load from `.txt` file, paste from Clipboard, or import **MakePlace `.json`** directly!
- **Deep Ownership Scanner:** Checks **Inventory**, **Chocobo Saddlebag**, **Retainers**, **Housing Storeroom**, and optionally **Currently Placed Furniture** (toggleable checkbox!) — works natively + integrates with **Allagan Tools** IPC and built-in local snapshot cache.
- **NPC vs. Universalis Price Planner:** Automatically detects items sold by Gil NPC Vendors (including Housing Merchants) and queries **Universalis** across your entire Data Center to group purchases by the cheapest World.
- **Smart Auto-Buyer:** Travels to each World via **Lifestream**, walks to the Market Board / NPC via **vnavmesh**, verifies live prices against your safety cap, and buys everything you're missing!
- **Safety Guards:** Live price-spike protection (+% / max Gil cap), minimum Gil savings threshold to justify World Travel, stack-size policy, and Inventory slot / Gil checks.
- **Bilingual UI:** English & Portuguese (EN / PT-BR).

## Commands
- `/hf` or `/housingfrenzy` — Open or close HousingFrenzy
