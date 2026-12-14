# Contracted

![About Y4NGZ](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/about-y4ngz.png)

<p align="center"><a href="https://soundcloud.com/y4ngz"><img src="https://img.shields.io/badge/SoundCloud-FF5500?style=for-the-badge&amp;logo=soundcloud&amp;logoColor=white" alt="Y4NGZ on SoundCloud"></a>&nbsp;&nbsp;&nbsp;<a href="https://www.youtube.com/@marylandcollective3007"><img src="https://img.shields.io/badge/YouTube-FF0000?style=for-the-badge&amp;logo=youtube&amp;logoColor=white" alt="Y4NGZ on YouTube"></a>&nbsp;&nbsp;&nbsp;<a href="https://www.instagram.com/officialy4ngz/"><img src="https://img.shields.io/badge/Instagram-E4405F?style=for-the-badge&amp;logo=instagram&amp;logoColor=white" alt="Y4NGZ on Instagram"></a>&nbsp;&nbsp;&nbsp;<a href="https://x.com/TheKiddY4ngz"><img src="https://img.shields.io/badge/X-000000?style=for-the-badge&amp;logo=x&amp;logoColor=white" alt="Y4NGZ on X"></a></p>

I am **Y4NGZ**, an up and coming rapper out of NYC/Detroit. All of my mods are inspired by the music I write. I want to thank all of you in the Lethal Company Modding Community for your kind words and support of all of my music. Without you I would never have been able to accomplish my dream of becoming a full time musician. I will be touring across the global southern hemisphere in Summer 2027. Dates and cities TBA. If there is somewhere you want me to visit please contact me on my [Soundcloud](https://soundcloud.com/y4ngz).

## Generative AI usage

The entire code base of this mod was created with generative AI. Assets are  
free, licensed, paid for, or generated with AI tools. If you do not wish to play  
with AI-generated content, do not install this mod.

## ![Features](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/strip-features.png)

### What Contracted does

Contracted adds objectives that have a reward for clearing it and a penalty for failing it. Contracts are automatically assigned to each moon and change after each moon landing, and a moon's contract stays fixed once you route to it. Escalations are random events that occur mid-round.

Rewards and penalties are set up into packages which can be set for each risk tier in the config. An example of a package would be a quota reduction as the reward, and a decrease in credits as the penalty. Current rewards include a quota cut, credits, items on the next landing's dropship, ship upgrades (with ShipSystems) and XP for every player (with Y4NGZ Upgrades). Current penalties include a quota increase or credits. By default rewards and penalties are set as below:

| Risk | Quota cut or rise |
| ---- | ----------------- |
| D    | 15%               |
| C    | 15%               |
| B    | 20%               |
| A    | 25%               |
| S    | 30%               |

Every contract can also set its own reward and penalty with `Reward Effects Override` and `Penalty Effects Override` in its config section. Blank uses the risk table and `none` turns that side off. Separate reward packages with `|`. An optional weight before `@` sets each package's chance. Each moon rolls one package. A penalty is always one package. This example gives Survey two weighted rewards and no penalty:

```ini
[Survey]
Reward Effects Override = 70@credits:150|30@next_landing_item:Shovel:2
Penalty Effects Override = none
```

![Contract card appearing after landing, then the view zooming out to the full screen](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/contract-card.webp)

![Contracts listed on the ship terminal, then the contract assignment on the ship monitor](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/terminal-ship-monitor.webp)

![End-of-round performance report](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/performance-report.webp)

### Contracts

#### Blackout Audit

The facility starts without power. Reset every breaker box; riskier moons have more.

![Blackout Audit](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/blackout-audit.webp)

---

#### Survey

Pick up the one-handed beacons and follow the arrow into the facility. Inside, blue means the site is above you and purple means below. When the ring turns green and the beeps speed up, drop the beacon. You have one second to pick it back up before it locks in place.

![Survey](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/survey.webp)

---

#### Containment Breach

The facility locks down and waves of the moon's own enemies spawn. Keep someone inside until the last wave ends.

![Containment Breach](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/containment-breach.webp)

---

#### Shadow Raid

Collect the drill and drop it in front of the container lock when the drill reads **DROP**. After the doors open, hold interact to unlatch the cache and take the hard drive.

![Shadow Raid](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/shadow-raid.webp)

---

#### Payload

Take the handle and use sprint on straight, level stretches. If the cart stalls, keep pushing briefly so it can back out. Park on the outward side of the ship magnet, release the cart and switch on the lever.

![Payload](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/payload.webp)

---

#### Whistleblower

Find the witness inside the facility. He can flee once on C or B moons and twice on A or S moons. When he runs out of room or gets winded, stay close and hold Interact for two seconds to secure him. His death also completes the job. If Blacksite takes him off the moon first, the contract fails.

![The Whistleblower hiding behind a shelf, then running off when spotted](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/whistleblower.webp)

---

#### Pest Control

Lure monsters onto the platform and drop the cage; its zap kills each capture. Riskier moons ask for more.

![Pest Control](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/pest-control.webp)

---

#### Waste Disposal

Load scrap until you reach the target, close the door and press Start. Each burn takes up to 60 seconds plus interruptions. Hold interact to repair a fault. The incinerator can fault on its own once per burn, and nearby enemies can still damage it. Collect the optional Fused Slag Ingot from the floor in front of the machine. It sells for 70% of the burned value by default.

![Waste Disposal](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/waste-disposal.webp)

With **Lategame Upgrades** installed, its five contracts (Data Retrieval, Extermination,
Extraction, Exorcism and Defusal) join the rotation, and its own contract shop stays off unless
the host turns it back on.

### Escalations

Each landing can draw one escalation, which starts a few minutes in.

#### The Stranger

A chainsaw killer hunts one crew member at a time by sound and sight. Knocking him down only stops him for a while.

![The Stranger](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/the-stranger.webp)

---

#### Blacksite Retrieval

A rival squad arrives by ship. Its raiders go for your objective, the Apparatus or the scrap, and call for backup when threatened.

![Blacksite Retrieval](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/blacksite-retrieval.webp)

---

#### The Congregation

Cultists gather outside for a ritual. Kill the Cult Leader or every cultist before it ends, or it summons a monster.

![The Congregation](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/contracted/congregation.webp)

### Configuration

Each contract has its own section with its on/off switch and where it can appear. Contracts with their own mechanics keep their balance values there too, such as `Breakers Required By Risk = C=1, B=2, A=3, S=4` in `Blackout Audit`. The shared reward and penalty tables and `Hazard Pay Percent By Weather` sit in `Contracts`. The quota rules sit in `Quota`. The escalations sit in `Escalations`. The Stranger also has its own section. For settings marked Host only, the host's value applies. The file is `BepInEx/config/com.y4ngz.company.cfg`.

### Asset credits

- [Chainsaw Attacks](https://assetstore.unity.com/packages/3d/animations/chainsaw-attacks-227373)
- [Chainsaw Industrial with Blood FX](https://assetstore.unity.com/packages/3d/props/weapons/chainsaw-industrial-with-blood-fx-88655)
- [ASGS Interactive IED Briefcase](https://assetstore.unity.com/packages/3d/props/weapons/asgs-interactive-ied-briefcase-290206)
- [HQ Shipping Container Modular](https://assetstore.unity.com/packages/3d/props/industrial/hq-shipping-container-modular-203201)
- [Keypad FREE](https://assetstore.unity.com/packages/3d/props/electronics/keypad-free-262151)
- [The Humble Bundle](https://pizzadoggy.itch.io/the-humble-bundle)
- [Payday 2 Drill](https://sketchfab.com/3d-models/payday-2-drill-3bb1dd716d2a4b8b9d794c6da71828ea)
- [Ophanim Throne Angel](https://assetstore.unity.com/packages/3d/characters/creatures/ophanim-throne-angel-281106)
- [SCP MTF Nine-Tailed Fox](https://sketchfab.com/3d-models/scp-mtf-ninetailedfox-2673984b99a24836986c9987d2977100)

## ![Compatibility](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/strip-compatibility.png)

| Mod                        | What it adds                                                                                                                                        |
| -------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------- |
| **LethalCCTV**             | Contract objectives show on the CCTV radar and feeds, and contract risk sets how likely security is.                                                |
| **Y4NGZ Monitor Takeover** | Its quota milestones can unlock contracts.                                                                                                          |
| **Y4NGZ Upgrades**         | Contract XP, and contract objectives on its Sixth Sense outline and Supervisor minimap perks.                                                       |
| **ShipSystems**            | The Stranger can break the ship's battery. Rewards can include its ship upgrades. Its keyboard terminal shows each moon's reward on the MOONS page. |
| **Better Armory**          | Blacksite guards carry its Assault Rifle. Without it, every soldier carries a baton.                                                                |
| **LethalConstellations**   | Contract allow and deny lists and weights can name constellations.                                                                                  |
| **More Company**           | When the crew is larger than the round-end report has rows (four by default), the vanilla report page shows every player.                           |
| **DarmuhsTerminalStuff**   | Each moon in its list shows its contract.                                                                                                           |
| **GeneralImprovements**    | Its monitors show the same ship monitor text, REWARD line included.                                                                                 |
| **QuotaOverhaul**          | It owns the quota, so the default rewards and penalties become credits: 60 for D and C, 80 for B, 100 for A and 120 for S.                          |

## ![Bugs](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/strip-bugs.png)

Report bugs at [https://github.com/y4ngz313/Contracted/issues](https://github.com/y4ngz313/Contracted/issues).

## ![More music by Y4NGZ](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/strip-more-music.png)

- **[y4ngz freestyle (y4ngz)(prod. kmankillerxxx)](https://soundcloud.com/ea-bundy/y4ngz-freestyle)**: nothing written down for this. almost five minutes off the top and i only regret some of it.
- **[Master Plan](https://soundcloud.com/ethan-aa/master-plan)**: there was no plan. i named it after i finished.
- **[EABUNDYDISS](https://soundcloud.com/y4ngz/eabundydiss)**: it's a diss track. we're fine. mostly.
