# BloogBot - Tam Teknik Dokümantasyon

## 1. Proje Özeti

BloogBot, World of Warcraft'ın eski sürümleri (Vanilla 1.12.1, TBC 2.4.3, WotLK 3.3.5) için yazılmış bir **in-process bot**tur. DLL injection yöntemiyle WoW.exe sürecine enjekte olur ve oyun içinde otomatik grinding, loot, vendor, navigasyon gibi işlemleri gerçekleştirir.

---

## 2. Genel Mimari

```
[Bootstrapper.exe]  ──CreateProcess──>  [WoW.exe]
        │                                    │
        └──DLL Injection (Loader.dll)────────┘
                                             │
                                    [BloogBot.dll + Navigation.dll + FastCall.dll]
                                             │
                                    [Bot Profile DLL'leri (FrostMageBot.dll, vs.)]
```

### Başlatma Akışı (Startup Flow)

1. **Bootstrapper.exe** → `bootstrapperSettings.json`'dan WoW.exe yolunu okur
2. **CreateProcess** ile WoW.exe'yi başlatır
3. **VirtualAllocEx** + **WriteProcessMemory** ile Loader.dll yolunu WoW.exe belleğine yazar
4. **CreateRemoteThread** ile WoW.exe içinde `LoadLibraryW(Loader.dll)` çağrısı tetikler
5. **Loader.dll** (C++) → BloogBot.dll'yi yükler (managed .NET DLL)
6. **BloogBot.dll** → `Loader.cs` içindeki `Load()` metodu çağrılır, WPF UI thread'i başlatır
7. **Navigation.dll** (C++) → Detour/Recast tabanlı pathfinding kütüphanesi yüklenir
8. **FastCall.dll** (C++) → Fastcall convention ile oyun fonksiyonlarını çağırmak için kullanılır

---

## 3. Proje Yapısı ve Modüller

### 3.1 Bootstrapper (`Bootstrapper/`)

- **Dil:** C# (.NET Framework 4.6.1)
- **Görev:** WoW.exe'yi başlatıp DLL injection yapmak
- **Dosyalar:**
  - `Program.cs` – Ana giriş noktası, CreateProcess + DLL injection
  - `BootstrapperSettings.cs` – JSON ayar modeli (`PathToWoW`)
  - `WinImports.cs` – Windows API P/Invoke tanımları
- **Çıktı:** `Bot/Bootstrapper.exe`

### 3.2 Loader (`Loader/`)

- **Dil:** C++ (Native DLL)
- **Görev:** .NET CLR'yi WoW.exe içinde başlatıp BloogBot.dll'yi yüklemek
- **Çıktı:** `Bot/Loader.dll`

### 3.3 FastCall (`FastCall/`)

- **Dil:** C++ (Native DLL)
- **Görev:** WoW'un \_\_fastcall convention kullanan iç fonksiyonlarını çağırabilmek
- **Çıktı:** `Bot/FastCall.dll`

### 3.4 Navigation (`Navigation/`)

- **Dil:** C++ (Native DLL)
- **Görev:** Detour/Recast ile pathfinding (yol bulma)
- **Önemli Dosyalar:**
  - `Navigation.cpp/h` – Ana C API (CalculatePath, FreePathArr)
  - `MoveMap.cpp/h` – mmap/mmtile dosyalarını yükler
  - `PathFinder.cpp/h` – Detour NavMesh üzerinde yol hesaplar
  - `Detour/` – Detour kütüphanesi (dtNavMesh, dtNavMeshQuery)
  - `g3dlite/` – 3D matematik kütüphanesi
- **mmaps Yolu:** DLL'in bulunduğu klasörde `mmaps\` alt dizinini arar
- **Çıktı:** `Bot/Navigation.dll`

### 3.5 BloogBot (`BloogBot/`)

- **Dil:** C# (.NET Framework 4.6.1, WPF)
- **Görev:** Ana bot mantığı, UI, ayarlar, veritabanı, oyun nesneleri
- **Alt Klasörler:**
  - `AI/` – Bot state machine, ortak state'ler
  - `Game/` – Oyun bellek okuma, ObjectManager, pozisyon, büyüler
  - `UI/` – WPF arayüz (MainWindow, MainViewModel)
- **Önemli Dosyalar:**
  - `Loader.cs` – Enjeksiyon sonrası giriş noktası
  - `BotLoader.cs` – MEF ile bot profil DLL'lerini yükler
  - `BotSettings.cs` – botSettings.json modeli
  - `Navigation.cs` – Navigation.dll C# wrapper (P/Invoke)
  - `ClientHelper.cs` – WoW client versiyonunu algılar (3.3.5, 2.4.3, 1.12.1)
  - `ObjectManager.cs` – Oyun nesnelerini bellek üzerinden okur
  - `MemoryManager.cs` – Bellek okuma/yazma yardımcıları
  - `HackManager.cs` – Memory hack'leri yönetir
  - `Repository.cs` / `SqliteRepository.cs` / `TSqlRepository.cs` – Veritabanı katmanı
  - `ThreadSynchronizer.cs` – WoW main thread ile senkronizasyon

### 3.6 Bot Profilleri (Her biri ayrı DLL)

Her sınıf/spec için ayrı bir proje:

| Proje                   | Bot Adı             | Açıklama                      |
| ----------------------- | ------------------- | ----------------------------- |
| `FrostMageBot`          | Frost Mage          | Frost Mage grinding rotasyonu |
| `ArcaneMageBot`         | Arcane Mage         | Arcane Mage rotasyonu         |
| `ArmsWarriorBot`        | Arms Warrior        | Arms Warrior rotasyonu        |
| `FuryWarriorBot`        | Fury Warrior        | Fury Warrior rotasyonu        |
| `AfflictionWarlockBot`  | Affliction Warlock  | DoT tabanlı warlock           |
| `ShadowPriestBot`       | Shadow Priest       | Shadow Priest rotasyonu       |
| `BalanceDruidBot`       | Balance Druid       | Moonkin rotasyonu             |
| `FeralDruidBot`         | Feral Druid         | Melee druid                   |
| `BackstabRogueBot`      | Backstab Rogue      | Backstab rotasyonu            |
| `CombatRogueBot`        | Combat Rogue        | Combat rotasyonu              |
| `RetributionPaladinBot` | Retribution Paladin | Ret pala                      |
| `ProtectionPaladinBot`  | Protection Paladin  | Prot pala                     |
| `ProtectionWarriorBot`  | Protection Warrior  | Prot warr                     |
| `BeastmasterHunterBot`  | Beastmaster Hunter  | BM hunter + pet yönetimi      |
| `EnhancementShamanBot`  | Enhancement Shaman  | Enhance shaman                |
| `ElementalShamanBot`    | Elemental Shaman    | Elemental shaman              |
| `TestBot.cs`            | Test Bot            | Test amaçlı                   |

Her bot profili `IBot` interface'ini implement eder ve şu state'leri içerir:

- **RestState** – Yemek/içmek, HP/Mana regeneration
- **BuffSelfState** – Buff uygulamak
- **MoveToTargetState** – Hedefe doğru yürümek
- **CombatState** – Savaş rotasyonu
- **PowerlevelCombatState** – Powerlevel modu savaşı

---

## 4. State Machine Mimarisi

Bot bir **Stack-based State Machine** kullanır:

```
Stack<IBotState> botStates;
```

Her tick'te stack'in en üstündeki state'in `Update()` metodu çağrılır. State'ler:

1. **GrindState** – Ana döngü. Hedef bulur, alt state'leri push eder
2. **MoveToHotspotWaypointState** – Hotspot waypoint'lerine yürür
3. **MoveToTargetState** – Hedefe yaklaşır (Navigation ile)
4. **CombatState** – Savaş sıklığı (her bot kendi rotasyonunu tanımlar)
5. **LootState** – Mob'u lootlar
6. **RestState** – HP/Mana tazeleme
7. **MoveToCorpseState** – Ölünce corpse'a yürür
8. **SellItemsState** – NPC'ye satış
9. **RepairEquipmentState** – Ekipman tamiri
10. **TravelState** – Travel path üzerinde hareket
11. **StuckState** – Takılı kalınca kurtarma

---

## 5. Navigation Sistemi (Pathfinding)

### mmaps Nedir?

- **mmaps** = Movement Maps. WoW oyun dünyasının navigasyon mesh dosyalarıdır.
- Detour/Recast kütüphanesi tarafından kullanılır.
- Her harita için `.mmap` (harita tanım) ve `.mmtile` (tile parçaları) dosyaları vardır.

### Dosya Formatı

- `000.mmap` – MapId 0 (Eastern Kingdoms) tanım dosyası
- `0002239.mmtile` – MapId 000, Tile [22,39] navigasyon verisi
  - İlk 3 karakter: MapId (zero-padded)
  - 4-5. karakterler: X koordinatı
  - 6-7. karakterler: Y koordinatı

### Çalışma Prensibi

1. `Navigation.cs` (C#) → `Navigation.dll` (C++) fonksiyonlarını P/Invoke ile çağırır
2. `Navigation.cpp` → `GetMmapsPath()` ile DLL'in olduğu dizinde `mmaps\` klasörünü bulur
3. `MoveMap.cpp` → İlgili haritanın `.mmap` ve `.mmtile` dosyalarını yükler
4. `PathFinder.cpp` → dtNavMeshQuery ile iki nokta arasında yol hesaplar
5. Sonuç: XYZ koordinat dizisi olarak C#'a döner

### mmaps Dizini

```
Bot/mmaps/
├── 000.mmap          (Eastern Kingdoms)
├── 0002239.mmtile    (tile verisi)
├── 0002240.mmtile
├── 001.mmap          (Kalimdor)
├── ...
└── (toplam ~4276 dosya)
```

---

## 6. Yapılandırma Dosyaları

### `bootstrapperSettings.json`

```json
{
  "PathToWoW": "C:\\Users\\Furkan\\Downloads\\World of Warcraft 3.3.5a\\WoW.exe"
}
```

- WoW.exe'nin tam yolu

### `botSettings.json`

Önemli ayarlar:

- `DatabaseType`: `"sqlite"` veya `"mssql"`
- `CurrentBotName`: Kullanılacak bot profili (örn: `"Frost Mage"`)
- `GrindingHotspotId`: Grinding hotspot ID
- `Food` / `Drink`: Yemek/içecek isimleri
- `LevelRangeMin/Max`: Hedef mob level aralığı
- `CreatureType*`: Hangi mob tiplerini hedefleyeceği
- `DiscordBotEnabled`: Discord entegrasyonu (false ile kapatılabilir)
- Killswitch ayarları (güvenlik)

---

## 7. Build ve Çalıştırma

### Gereksinimler

- Visual Studio 2022
- .NET Framework 4.6.1 SDK
- C++ Build Tools (MSVC v143, Windows 10 SDK)
- x86 (32-bit) platform hedefi

### Build Çıktısı

Tüm projeler `Bot/` klasörüne çıktı verir:

```
Bot/
├── Bootstrapper.exe       (Başlatıcı)
├── BloogBot.exe           (Ana bot - WPF)
├── Loader.dll             (C++ injector)
├── Navigation.dll         (C++ pathfinding)
├── FastCall.dll            (C++ fastcall helper)
├── FrostMageBot.dll       (Bot profilleri)
├── ArmsWarriorBot.dll
├── ...
├── botSettings.json
├── bootstrapperSettings.json
└── mmaps/                 (Navigasyon verileri)
    ├── 000.mmap
    ├── 0002239.mmtile
    └── ...
```

### Çalıştırma Adımları

1. `bootstrapperSettings.json`'da `PathToWoW` değerini ayarla
2. `botSettings.json`'da ayarları düzenle
3. mmaps dosyalarını `Bot/mmaps/` klasörüne koy
4. Visual Studio'da **Bootstrapper** projesini startup olarak ayarla
5. **Debug** (F5) ile çalıştır
6. WoW.exe otomatik açılır ve bot enjekte edilir

---

## 8. Desteklenen WoW Versiyonları

| Versiyon | Client              | Test Edilmiş Sunucular |
| -------- | ------------------- | ---------------------- |
| Vanilla  | 1.12.1 (build 5875) | Kronos, TurtleWoW      |
| TBC      | 2.4.3 (build 8606)  | Atlantiss              |
| WotLK    | 3.3.5 (build 12340) | Warmane                |

---

## 9. Veritabanı

Bot **SQLite** (yerel) veya **MSSQL** (Azure/yerel) destekler.

SQLite seçildiğinde otomatik yerel veritabanı oluşturulur. Tablolar:

- Hotspots – Grinding bölgeleri
- Npcs – Satıcı/tamirci NPC'leri
- TravelPaths – Seyahat yolları

Şema dosyaları:

- `SqliteSchema.SQL` – SQLite şeması
- `TSqlSchema.SQL` – MSSQL şeması
- `SqlSchema.SQL` – Genel şema (repo kökünde)

---

## 10. Güvenlik Mekanizmaları

- **WardenDisabler** – Blizzard'ın anti-cheat sistemi Warden'ı devre dışı bırakır
- **Killswitch'ler:**
  - Teleport algılama
  - Pozisyonda takılma algılama
  - State'de takılma algılama
  - Oyuncu hedefleme algılama
  - Oyuncu yakınlık algılama
- **StuckHelper** – Botun takılıp kalmadığını kontrol eder

---

## 11. Yeni Bot Profili Oluşturma

1. Yeni bir C# Class Library projesi oluştur
2. `IBot` interface'ini ve `Bot` base class'ını implement et
3. `[Export(typeof(IBot))]` MEF attribute'ü ekle
4. State sınıflarını oluştur (Rest, Combat, MoveToTarget, vs.)
5. `BotLoader.cs`'deki `botPaths` dizisine DLL adını ekle
6. Çıktıyı `Bot/` klasörüne yönlendir (`.csproj` OutputPath)

---

## 12. Klasör Yapısı Özeti

```
BloogBot/
├── BloogBot.sln              (Solution dosyası)
├── README.md
├── SqlSchema.SQL
├── Bootstrapper/              (WoW başlatıcı + DLL injector)
├── Loader/                    (C++ .NET host)
├── FastCall/                  (C++ fastcall helper)
├── Navigation/                (C++ Detour pathfinding)
│   ├── Detour/                (Recast/Detour kütüphanesi)
│   ├── g3dlite/               (3D math)
│   └── Utilities/
├── BloogBot/                  (Ana C# bot uygulaması)
│   ├── AI/                    (State machine + bot interface)
│   │   └── SharedStates/      (Ortak state'ler)
│   ├── Game/                  (Oyun bellek erişimi)
│   │   ├── Objects/           (WoWUnit, WoWPlayer, vs.)
│   │   ├── Enums/
│   │   ├── Frames/
│   │   └── Cache/
│   └── UI/                    (WPF arayüz)
├── FrostMageBot/              (Bot profilleri...)
├── ArmsWarriorBot/
├── ...
├── Docs/                      (Belgeler)
├── Bot/                       (Build çıktısı - .gitignore'da)
│   └── mmaps/                 (Navigasyon harita dosyaları)
└── BloogBotTests/             (Testler)
```
