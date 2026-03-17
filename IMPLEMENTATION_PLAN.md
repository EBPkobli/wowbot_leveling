# BloogBot — Lua-Driven Quest Engine Implementation Plan

> **Amaç:** Quest state yönetimini Lua tarafına taşıyarak yüzlerce tekil `LuaCallWithResult` çağrısını elimine etmek, kılavuz (guide) resume/matching mantığını state-based scoring ile güçlendirmek.

---

## Mevcut Durum Analizi

### Şu An Ne Var?

| Bileşen                                         | Durum     | Sorun                                                                          |
| ----------------------------------------------- | --------- | ------------------------------------------------------------------------------ |
| **GuideProgressResolver.cs** (~810 satır)       | Çalışıyor | Her quest kontrolü için ayrı `LuaCallWithResult` → yüzlerce Lua çağrısı, yavaş |
| **GuideMeState.cs** (~3200 satır)               | Çalışıyor | Tick-bazlı quest accept/turnin, her 10 tick'te tam snapshot                    |
| **GuideRunner.cs** (~180 satır)                 | Çalışıyor | Lineer adım ilerlemesi, sınırlı skip mantığı                                   |
| **RestedXPParser.cs** (~900 satır)              | Çalışıyor | Parse edilen veri zengin ama `.cast`, `.abandon`, `.skill` eksik               |
| **Lua Bridge** (`Functions.LuaCall/WithResult`) | Çalışıyor | Max 11 return value, `{0}`-`{10}` placeholder sistemi                          |

### Temel Sorunlar

1. **Performans:** `GuideProgressResolver` guide başlatılırken 200-500 ayrı `LuaCallWithResult` yapıyor (quest log scan + completed quest snapshot + objective checks)
2. **Completed Quest Snapshot:** `GetQuestsCompleted()` sonucu `bb_gm_qc_1`, `bb_gm_qc_2`... global değişkenlerle tek tek okunuyor — batching yok
3. **Resume Mantığı:** Anchor-based lineer tarama → guide kılavuzunun önerdiği state-based scoring yok
4. **Objective Progress Parsing:** C# tarafında string parsing — `"Wolves Slain: 2/10"` → regex ile ayrıştırma
5. **Snapshot Overhead:** `GuideMeState` her 10 tick'te zone/position/target/frame durumunu Lua üzerinden okuyor — gereksiz tekrar var
6. **Error Recovery:** Quest başarısız olursa veya NPC bulunamazsa fallback zayıf

---

## Mimari Hedef

```
┌──────────────────────────────────────────────────┐
│                    C# Tarafı                      │
│                                                    │
│  GuideRunner  ←→  GuideMeState  ←→  ResumeResolver │
│       ↕               ↕                   ↕        │
│  RestedXPParser   StepMatcher    QuestStateCache   │
│                                        ↕           │
│                               LuaBridge (tek çağrı)│
└──────────────────────┬───────────────────────────┘
                       │ LuaCall (batch)
                       ▼
┌──────────────────────────────────────────────────┐
│                  Lua Tarafı (WoW Client)          │
│                                                    │
│  QuestStateScanner.lua    (quest log + objectives) │
│  CompletedQuestCache.lua  (tamamlanmış questler)   │
│  ObjectiveParser.lua      (progress parse)         │
│  NpcInteraction.lua       (gossip + dialog akışı)  │
│  SnapshotBuilder.lua      (tüm state tek seferde)  │
└──────────────────────────────────────────────────┘
```

**Ana Prensip:** Lua tarafında tam state toplama → C# tarafına tek bir serialized string olarak gönderme → C# parse + matching.

---

## Uygulama Fazları

---

### Faz 1: Lua-Side Quest State Scanner (Yüksek Öncelik)

> **Etki:** GuideProgressResolver'ın 200+ Lua çağrısını TEK çağrıya düşürür

#### 1.1 — `BuildQuestRuntimeState` Lua Fonksiyonu

Lua tarafında çalışacak, tüm quest state'i tek seferde toplayacak bir fonksiyon:

```lua
-- Tek bir LuaCall ile çağrılacak
local function BuildQuestRuntimeState()
    local parts = {}

    -- 1) Active Quests + Objectives
    local numEntries, numQuests = GetNumQuestLogEntries()
    for i = 1, numEntries do
        local title, level, _, isHeader, _, isComplete, _, questID = GetQuestLogTitle(i)
        if not isHeader and questID then
            local objParts = {}
            local objCount = GetNumQuestLeaderBoards(i) or 0
            for j = 1, objCount do
                local desc, objType, done = GetQuestLogLeaderBoard(j, i)
                -- "objIdx|desc|type|done"
                table.insert(objParts, j.."|"..(desc or "").."|"..(objType or "").."|"..(done and "1" or "0"))
            end
            -- "QUEST:logIdx;questId;title;level;isComplete;objectives"
            local completionFlag = isComplete == 1 and "1" or (isComplete == -1 and "-1" or "0")
            table.insert(parts, "Q:"..i..";"..questID..";"..title..";"..level..";"..completionFlag..";"..table.concat(objParts, "~"))
        end
    end

    -- 2) Player Info
    local plevel = UnitLevel("player")
    local pxp = UnitXP("player")
    local pxpmax = UnitXPMax("player")
    local pmoney = GetMoney()
    table.insert(parts, "P:"..plevel..";"..pxp..";"..pxpmax..";"..pmoney)

    -- 3) Zone Info
    SetMapToCurrentZone()
    local px, py = GetPlayerMapPosition("player")
    local zone = GetRealZoneText()
    local subzone = GetSubZoneText()
    table.insert(parts, "Z:"..zone..";"..subzone..";"..(px or 0)..";"..(py or 0))

    return table.concat(parts, "\n")
end
```

**C# tarafında:**

- `Functions.LuaCallWithResult` ile tek çağrı
- Dönen string'i parse et → `QuestRuntimeState` nesnesi oluştur
- Bu nesneyi cache'le, max 2-3 saniyede bir yenile

#### 1.2 — Completed Quest Snapshot (Batch)

Mevcut sistem: `GetQuestsCompleted()` → her quest ID için ayrı global var okuma.  
**Yeni sistem:**

```lua
-- Tek çağrıda tüm completed quest ID'leri toplama
local ids = {}
local completed = GetQuestsCompleted()
if completed then
    for qid, _ in pairs(completed) do
        table.insert(ids, qid)
    end
end
{0} = table.concat(ids, ",")
```

**C# tarafında:**

- Tek bir string gelir: `"7,15,298,363,..."`
- `Split(',')` ile array'e çevir → `HashSet<int>`
- Bu snapshot guide başlatıldığında BİR KERE alınır

#### 1.3 — `QuestRuntimeState` C# Model

```csharp
public class QuestRuntimeState
{
    public List<ActiveQuest> ActiveQuests { get; set; }
    public HashSet<int> CompletedQuestIds { get; set; }
    public PlayerSnapshot Player { get; set; }
    public ZoneSnapshot Zone { get; set; }
    public DateTime CapturedAt { get; set; }
}

public class ActiveQuest
{
    public int QuestLogIndex { get; set; }
    public int QuestId { get; set; }
    public string Title { get; set; }
    public int Level { get; set; }
    public QuestCompletionState CompletionState { get; set; } // None, Complete, Failed
    public List<QuestObjective> Objectives { get; set; }
}

public class QuestObjective
{
    public int Index { get; set; }
    public string Description { get; set; }
    public string ObjectiveType { get; set; }
    public bool IsDone { get; set; }
    public int? CurrentProgress { get; set; }  // parsed from "2/10"
    public int? RequiredProgress { get; set; }  // parsed from "2/10"
}
```

#### Değişecek Dosyalar

| Dosya                                          | Değişiklik                                             | Boyut             |
| ---------------------------------------------- | ------------------------------------------------------ | ----------------- |
| `GuideProgressResolver.cs`                     | Tüm Lua çağrıları → `QuestRuntimeState` kullanımı      | **Büyük**         |
| `GuideMeState.cs`                              | Snapshot mantığı → `QuestRuntimeState` cache kullanımı | **Orta**          |
| `Functions.cs` veya yeni `QuestStateReader.cs` | Yeni Lua batch fonksiyonları                           | **Yeni dosya**    |
| `BloogBot/GuideMe/Models/`                     | `QuestRuntimeState` + alt modeller                     | **Yeni dosyalar** |

---

### Faz 2: State-Based Resume Scoring (Yüksek Öncelik)

> **Etki:** Guide resume kalitesini dramatik artırır — kılavuzun önerdiği yaklaşım

#### 2.1 — GuideStep'e Machine-Readable Conditions Ekleme

Mevcut `GuideStep` modelinde zaten quest ID'ler, objective index'ler var. Ek olarak:

```csharp
// GuideStep'e eklenecek (RestedXPParser'dan türetilecek)
public class StepMatchConditions
{
    public List<int> RequiredCompletedQuestIds { get; set; }  // Bu adımdan önce bitmiş olmalı
    public List<int> RequiredActiveQuestIds { get; set; }     // Quest log'da olmalı
    public List<int> RequiredNotCompletedQuestIds { get; set; } // Henüz bitmemiş olmalı
    public List<ObjectiveMatcher> ObjectiveMatchers { get; set; }
    public int? MinPlayerLevel { get; set; }
    public string ExpectedZone { get; set; }
}

public class ObjectiveMatcher
{
    public int QuestId { get; set; }
    public int? ObjectiveIndex { get; set; }
    public string ContainsText { get; set; }
    public bool? MustBeDone { get; set; }
}
```

#### 2.2 — StepMatchConditions'ı RestedXPParser'dan Türetme

Parser zaten quest action'ları (accept/turnin/complete) ve önceki adımları biliyor. Bunlardan otomatik olarak:

- `.accept 363` → `RequiredNotCompletedQuestIds += [363]`
- `.turnin 363` → `RequiredActiveQuestIds += [363]`, objective'ler tamamlanmış olmalı
- `.complete 363,1` → `RequiredActiveQuestIds += [363]`, `ObjectiveMatchers += { questId:363, index:1, mustBeDone:false }`
- Önceki adımlardaki `.turnin` → sonraki adımlar için `RequiredCompletedQuestIds`
- `#level N` → `MinPlayerLevel = N`

#### 2.3 — Score-Based Matching Algorithm

```csharp
public class StepScorer
{
    public (bool valid, int score) ScoreStep(GuideStep step, QuestRuntimeState state)
    {
        int score = 0;
        bool valid = true;

        // 1. Completed quest prerequisites (+20 each, invalid if missing)
        // 2. Active quest presence (+25 each, invalid if missing)
        // 3. Objective matchers (+30 match, +15 done-state match, -10 mismatch)
        // 4. Zone match (+10)
        // 5. Level match (+5)

        return (valid, score);
    }
}
```

#### 2.4 — Yeni ResumeResolver

```csharp
public class ResumeResolver
{
    public int ResolveBestStep(List<GuideStep> steps, QuestRuntimeState state)
    {
        // 1. Her adımı skorla
        // 2. Geçersiz adımları filtrele
        // 3. Skora göre sırala
        // 4. Minimum eşik kontrolü (confidence threshold = 40)
        // 5. En iyi adımı döndür
        // 6. Eşik geçilemezse → en erken güvenli adım (fallback)
    }
}
```

#### Değişecek Dosyalar

| Dosya                      | Değişiklik                                   | Boyut          |
| -------------------------- | -------------------------------------------- | -------------- |
| `GuideProgressResolver.cs` | Tamamen yeniden yazılacak → `ResumeResolver` | **Büyük**      |
| `RestedXPParser.cs`        | `StepMatchConditions` türetme mantığı ekleme | **Orta**       |
| `GuideStep` model          | `StepMatchConditions` property ekleme        | **Küçük**      |
| Yeni `StepScorer.cs`       | Scoring algoritması                          | **Yeni dosya** |
| Yeni `ResumeResolver.cs`   | Final resume seçimi                          | **Yeni dosya** |

---

### Faz 3: Objective Progress Parser (Orta Öncelik)

> **Etki:** Daha güçlü step matching, sayısal ilerleme karşılaştırma

#### 3.1 — Lua-Side Parsing

Objective text'i (`"Wolves Slain: 2/10"`) Lua tarafında parse edip `current/required` olarak gönderme:

```lua
local function ParseObjective(desc)
    local current, required = string.match(desc, "(%d+)/(%d+)")
    if current then
        return tonumber(current), tonumber(required)
    end
    return nil, nil
end
```

Bu zaten Faz 1'deki `BuildQuestRuntimeState` içine entegre edilebilir.

#### 3.2 — C# Side Fallback

Lua parse edemezse C# tarafında regex fallback:

```csharp
private static readonly Regex ProgressRegex = new Regex(@"(\d+)/(\d+)$");
```

#### Değişecek Dosyalar

| Dosya                  | Değişiklik                                      | Boyut     |
| ---------------------- | ----------------------------------------------- | --------- |
| Faz 1'deki Lua kodu    | Parse mantığı ekleme                            | **Küçük** |
| `QuestObjective` model | `CurrentProgress`, `RequiredProgress` zaten var | **Yok**   |
| `QuestStateReader.cs`  | Fallback parser                                 | **Küçük** |

---

### Faz 4: GuideMeState Snapshot Optimizasyonu (Orta Öncelik)

> **Etki:** Runtime performance iyileştirmesi — tick başına daha az Lua çağrısı

#### 4.1 — Snapshot Birleştirme

Mevcut durum: `GuideMeState` her 10 tick'te 8-12 ayrı `LuaCallWithResult` yapıyor:

- Zone bilgisi (3 call)
- Position (1 call)
- Target bilgisi (4 call)
- Frame durumu (2 call)

**Yeni:** Tek bir Lua bloğu ile tüm snapshot'ı al:

```lua
-- Tek çağrıda tüm snapshot
SetMapToCurrentZone()
local px, py = GetPlayerMapPosition("player")
{0} = GetRealZoneText()
{1} = GetSubZoneText()
{2} = px
{3} = py
{4} = UnitExists("target") and UnitName("target") or ""
{5} = UnitIsDead("target") and "1" or "0"
{6} = GossipFrame:IsShown() and "1" or "0"
{7} = MerchantFrame:IsShown() and "1" or "0"
{8} = QuestFrame:IsShown() and "1" or "0"
{9} = UnitLevel("player")
{10} = GetMoney()
```

11 return value sınırına dikkat — gerekirse 2 çağrıya böl.

#### 4.2 — Smart Caching

- Zone bilgisi: 30 tick'te bir yenile (zone sık değişmez)
- Quest progress: grinding sırasında 5 tick'te bir
- Frame durumu: her tick (UI etkileşimi için kritik)
- Player level/XP: 60 tick'te bir

#### Değişecek Dosyalar

| Dosya                 | Değişiklik                             | Boyut     |
| --------------------- | -------------------------------------- | --------- |
| `GuideMeState.cs`     | Snapshot mantığı birleştirme + caching | **Orta**  |
| `QuestStateReader.cs` | Cache mekanizması                      | **Küçük** |

---

### Faz 5: NPC Interaction Lua Akışı (Düşük Öncelik)

> **Etki:** Quest accept/turnin güvenilirliği artırma

#### 5.1 — Gossip Frame Detection İyileştirmesi

Mevcut: Tick-bazlı hardcoded bekleme (tick 2 → gossip, tick 12 → accept).  
**Yeni:** Event/state-driven yaklaşım:

```lua
-- Gossip frame açık mı kontrol et
{0} = GossipFrame:IsShown() and "1" or "0"
{1} = QuestFrame:IsShown() and "1" or "0"
{2} = QuestFrameGreetingPanel:IsShown() and "1" or "0"
{3} = QuestFrameDetailPanel:IsShown() and "1" or "0"
{4} = QuestFrameProgressPanel:IsShown() and "1" or "0"
{5} = QuestFrameRewardPanel:IsShown() and "1" or "0"
```

Böylece hangi panel açık olduğuna göre doğru aksiyonu al — hardcoded tick bekleme yerine.

#### 5.2 — Batch Quest Accept/Turnin

Birden fazla quest accept edecekse tek bir Lua bloğunda:

```lua
-- Birden fazla quest'i aynı NPC'den al
for i = 1, GetNumGossipAvailableQuests() do
    local title = select((i-1)*3+1, GetGossipAvailableQuests())
    if title == "Quest A" or title == "Quest B" then
        SelectGossipAvailableQuest(i)
        AcceptQuest()
    end
end
```

#### 5.3 — Reward Selection İyileştirmesi

Kılavuzdaki `GetNumQuestChoices()`, `GetQuestItemLink()`, `GetItemInfo()` API'leri zaten kullanılıyor.
İyileştirme: reward seçimini tek Lua bloğunda yap, C# tarafına sadece seçilen index'i gönder.

#### Değişecek Dosyalar

| Dosya                          | Değişiklik                          | Boyut          |
| ------------------------------ | ----------------------------------- | -------------- |
| `GuideMeState.cs`              | ProcessingQuests faz yeniden yazımı | **Büyük**      |
| Yeni `NpcInteractionHelper.cs` | Lua quest dialog akış yönetimi      | **Yeni dosya** |

---

### Faz 6: Telemetry & Debug Logging (Düşük Öncelik)

> **Etki:** Debug kolaylığı, sorun teşhisi

#### 6.1 — Quest State Logging

Her guide başlatıldığında ve her step geçişinde:

- Mevcut `QuestRuntimeState` dump'ı
- Candidate step skorları
- Seçilen step ve confidence seviyesi
- Skip edilen step'ler ve sebepleri

#### 6.2 — Objective Progress Tracking

Grinding sırasında objective ilerleme logları:

```
[12:34:56] Quest 363 Obj 1: "Scarlet Converts slain: 6/10" (+1)
[12:34:58] Quest 363 Obj 1: "Scarlet Converts slain: 7/10" (+1)
```

#### Değişecek Dosyalar

| Dosya               | Değişiklik                   | Boyut     |
| ------------------- | ---------------------------- | --------- |
| `Logger.cs`         | Quest-specific log metotları | **Küçük** |
| `ResumeResolver.cs` | Score loging                 | **Küçük** |
| `GuideMeState.cs`   | Progress logging             | **Küçük** |

---

## Değişiklik Etkisi Özeti

### Dosya Bazında Etki Haritası

| Dosya                               |    Etki Seviyesi     |   Faz   | Açıklama                                                |
| ----------------------------------- | :------------------: | :-----: | ------------------------------------------------------- |
| `GuideProgressResolver.cs`          | 🔴 Tam yeniden yazım |  1, 2   | Yüzlerce Lua çağrısı → tek batch + score-based matching |
| `GuideMeState.cs`                   | 🟠 Büyük değişiklik  | 1, 4, 5 | Snapshot birleştirme, quest interaction iyileştirme     |
| `RestedXPParser.cs`                 |  🟡 Orta değişiklik  |    2    | StepMatchConditions türetme mantığı ekleme              |
| `GuideRunner.cs`                    | 🟢 Küçük değişiklik  |    2    | ResumeResolver entegrasyonu                             |
| `Functions.cs`                      | 🟢 Küçük değişiklik  |    1    | Batch Lua çağrı helper'ları                             |
| **Yeni: `QuestStateReader.cs`**     |    🆕 Yeni dosya     |  1, 3   | Lua batch quest state okuma + parse                     |
| **Yeni: `QuestRuntimeState.cs`**    |    🆕 Yeni dosya     |    1    | State modelleri                                         |
| **Yeni: `StepScorer.cs`**           |    🆕 Yeni dosya     |    2    | Scoring algoritması                                     |
| **Yeni: `ResumeResolver.cs`**       |    🆕 Yeni dosya     |    2    | Final resume seçimi                                     |
| **Yeni: `NpcInteractionHelper.cs`** |    🆕 Yeni dosya     |    5    | Quest dialog yönetimi                                   |

### Sayısal Özet

| Metrik                             | Mevcut                | Hedef                            |
| ---------------------------------- | --------------------- | -------------------------------- |
| Guide başlatma Lua çağrısı         | 200-500               | **2-5**                          |
| Tick başına Lua çağrısı (snapshot) | 8-12                  | **1-2**                          |
| Resume matching doğruluğu          | Anchor-based (lineer) | **Score-based (en iyi eşleşme)** |
| Quest state okuma süresi           | ~2-5 saniye           | **<200ms**                       |
| Yeni dosya sayısı                  | —                     | 4-5                              |
| Ağır değişiklik dosya sayısı       | —                     | 2 (Resolver + GuideMeState)      |
| Hafif değişiklik dosya sayısı      | —                     | 3-4                              |

---

## Uygulama Sırası ve Bağımlılıklar

```
Faz 1 ─────── QuestStateReader + Lua Batch
  │
  ├─→ Faz 2 ─── Score-Based Resume (Faz 1'e bağımlı)
  │     │
  │     └─→ Faz 6 ─── Telemetry (Faz 2'ye bağımlı)
  │
  ├─→ Faz 3 ─── Objective Parser (Faz 1 ile paralel yapılabilir)
  │
  ├─→ Faz 4 ─── Snapshot Optimizasyonu (Faz 1'den bağımsız)
  │
  └─→ Faz 5 ─── NPC Interaction (Faz 4'ten sonra)
```

**Önerilen uygulama akışı:**

1. **Faz 1** → En kritik, her şeyin temeli
2. **Faz 3** → Faz 1 ile birlikte yapılabilir (objective parsing)
3. **Faz 2** → Faz 1 bitince hemen başla (resume scoring)
4. **Faz 4** → Faz 1-2 stabil olunca (runtime optim)
5. **Faz 5** → En son (NPC interaction iyileştirme)
6. **Faz 6** → Faz 2 ile paralel (debug logging)

---

## Risk ve Dikkat Edilecekler

### ⚠️ Lua String Sınırı

`LuaCallWithResult` max 11 return value destekliyor (`{0}`-`{10}`). Batch scanner'da tek bir büyük string döndürüp C# tarafında parse etmek daha güvenli.

### ⚠️ Async Completed Quest Query

`QueryQuestsCompleted()` asenkron — `QUEST_QUERY_COMPLETE` event'i beklenmeli. Mevcut kodda `GetQuestsCompleted()` direkt çağrılıyor, bu server-side query gerektirebilir. İlk çalıştırmada bir bekleme mekanizması eklenebilir, ya da `IsQuestFlaggedCompleted(id)` per-quest alternatif kullanılabilir.

### ⚠️ Quest Log Header'ları

`GetQuestLogTitle()` header entry'ler de döndürür — `isHeader == true` olanlar atlanmalı (mevcut kodda zaten yapılıyor).

### ⚠️ Localization

Objective text'ler client diline bağlı. Text matching yerine quest ID + objective index tercih edilmeli. Mevcut RXP guide'lar zaten quest ID bazlı.

### ⚠️ Geriye Dönük Uyumluluk

Mevcut `GuideRunner`/`GuideMeState` arayüzü korunmalı. `IBotState` stack yapısı değişmemeli. Değişiklikler internal implementasyonda olmalı.

### ⚠️ Race Condition

Lua çağrıları ana thread'de yapılmalı (WoW FrameScript kısıtlaması). Mevcut yapı zaten bunu garanti ediyor (`ObjectManager` callback'i içinde çalışıyor).

---

## Sonuç

**En büyük kazanç Faz 1 + Faz 2'den gelecek:**

- Lua çağrı sayısı %95+ azalma
- Resume doğruluğu lineer → score-based
- Quest state okuma 10-50x hızlanma

**Toplam etkilenen satır:** ~2500-3000 satır (yeniden yazım + yeni kod)  
**Yeni dosya:** 4-5 adet  
**Mevcut dosya değişikliği:** 5-6 adet  
**Kapsam dışı:** Bot combat logic, navigation, class-specific state'ler, UI (bunlar değişmeyecek)
