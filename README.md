# Microservices Platform (CompanyService · UserService · NotificationService)

Розподілена система на .NET з шаровою архітектурою (API → Application → Domain → Infrastructure), CQRS, PostgreSQL та асинхронною взаємодією через RabbitMQ (MassTransit).

---

## Зміст

1. [Структура рішення](#1-структура-рішення)
2. [Детермінований запуск системи](#2-детермінований-запуск-системи)
3. [Архітектура](#3-архітектура)
4. [Опис API](#4-опис-api)
5. [Розподіл відповідальності](#5-розподіл-відповідальності)
6. [Аналіз вузьких місць (Bottleneck Analysis)](#6-аналіз-вузьких-місць-bottleneck-analysis)
7. [Лабораторна робота 6 — Реплікація PostgreSQL](#7-лабораторна-робота-6--реплікація-postgresql)

---

## 1. Структура рішення

```text
├── Contracts/                      # Спільні контракти подій (CompanyCreated тощо)
│
├── CompanyService.API              # HTTP-ендпоінти, DI, Swagger
├── CompanyService.Application      # CQRS: Commands, Queries, DTOs, Mappings, Validators
│   ├── Commands/ (CreateCompany, UpdateCompany, DeleteCompany)
│   ├── Queries/
│   ├── DTOs/  Mappings/  Validators/
├── CompanyService.Domain           # Entities (Company), Interfaces (ICompanyRepository)
├── CompanyService.Infrastructure   # EF Core DbContext, Migrations, CompanyRepository,
│                                   # UnitOfWork, MassTransit/RabbitMQ (CollectionExtensionsService)
│
├── UserService.API
├── UserService.Application
├── UserService.Domain
├── UserService.Infrastructure
│
├── NotificationService.Domain
├── NotificationService.Infrastructure   # NotificationDbContext, EmailSettings (DTOs)
└── NotificationService.Worker           # Background worker: споживання подій, відправка email
```

**Стек:** .NET (`TODO: версія`), ASP.NET Core Web API, EF Core + Npgsql (PostgreSQL), MassTransit + RabbitMQ, FluentValidation (`TODO: підтвердити`), Docker / Docker Compose.

---

## 2. Детермінований запуск системи

Мета: на чистій машині отримати однаковий результат за однакових кроків — без ручного втручання в БД чи брокер.

### 2.1. Передумови

| Інструмент | Версія |
|---|---|
| Docker Engine | ≥ 24.x |
| Docker Compose | v2 (`docker compose`) |
| .NET SDK (лише для локальної розробки без Docker) | `TODO` |
| Git | будь-яка актуальна |

### 2.2. Запуск у Docker (рекомендовано)

```bash
# 1. Клонування
git clone <URL_РЕПОЗИТОРІЮ>
cd <ПАПКА_РЕПОЗИТОРІЮ>

# 2. (за потреби) змінні оточення
cp .env.example .env        # TODO: створити .env.example

# 3. Чиста збірка та запуск
docker compose down -v      # гарантує чистий стан (видаляє томи)
docker compose build --no-cache
docker compose up -d

# 4. Перевірка стану
docker compose ps
docker compose logs -f
```

### 2.3. Порядок старту та гарантії детермінованості

1. **PostgreSQL** — піднімається першим (healthcheck `pg_isready`).
2. **RabbitMQ** — хост у коді `rabbitmq`, `guest/guest` (лише для розробки!). Management UI: `http://localhost:15672`.
3. **CompanyService.API / UserService.API** — стартують після готовності БД і брокера (`depends_on` з `condition: service_healthy`).
4. **NotificationService.Worker** — при старті **автоматично застосовує міграції** (`db.Database.Migrate()`) з **retry-циклом: до 10 спроб з інтервалом 3 с**, тому порядок старту з БД не критичний.

> Імена сервісів у `docker-compose.yml` мають збігатися з тими, що використані в конфігурації: хост брокера — `rabbitmq`, рядок підключення — `ConnectionStrings:PostgreSQLConnection`.

### 2.4. Конфігурація

| Параметр | Де | Приклад |
|---|---|---|
| `ConnectionStrings:PostgreSQLConnection` | API / Worker | `Host=postgres;Port=5432;Database=<db>;Username=<u>;Password=<p>` |
| `EmailSettings` (SMTP host, port, user, password, from) | `NotificationService.Worker` | секція `EmailSettings` в `appsettings.json` |
| RabbitMQ host / user / password | `CollectionExtensionsService.AddInfrastructure` | `rabbitmq` / `guest` / `guest` |

### 2.5. Порти (TODO: підставити свої)

| Сервіс | URL |
|---|---|
| CompanyService.API | `http://localhost:5001` |
| UserService.API | `http://localhost:5002` |
| RabbitMQ Management | `http://localhost:15672` |
| PostgreSQL | `localhost:5432` |

### 2.6. Локальний запуск без Docker (альтернатива)

```bash
# Інфраструктура
docker compose up -d postgres rabbitmq

# Міграції (для CompanyService)
dotnet ef database update \
  --project CompanyService.Infrastructure \
  --startup-project CompanyService.API

# Запуск сервісів (в окремих терміналах)
dotnet run --project CompanyService.API
dotnet run --project UserService.API
dotnet run --project NotificationService.Worker
```

### 2.7. Зупинка

```bash
docker compose down        # зупинка
docker compose down -v     # зупинка + видалення даних
```

---

## 3. Архітектура

### 3.1. Загальна схема

```mermaid
flowchart LR
    Client([Client / Swagger UI])

    subgraph CS[CompanyService]
        CAPI[API] --> CApp[Application<br/>CQRS]
        CApp --> CDom[Domain]
        CApp --> CInf[Infrastructure<br/>Repository + UnitOfWork]
    end

    subgraph US[UserService]
        UAPI[API] --> UApp[Application] --> UDom[Domain]
        UApp --> UInf[Infrastructure]
    end

    subgraph NS[NotificationService]
        NW[Worker<br/>Consumer] --> NInf[Infrastructure]
    end

    Client -->|HTTP| CAPI
    Client -->|HTTP| UAPI
    CAPI -. "HTTP (за потреби)" .-> UAPI

    CInf --> DB1[(PostgreSQL<br/>Company DB)]
    UInf --> DB2[(PostgreSQL<br/>User DB)]
    NInf --> DB3[(PostgreSQL<br/>Notification DB)]

    CInf -->|publish events| MQ{{RabbitMQ}}
    MQ -->|consume events| NW
    NW -->|SMTP| Mail[(Email Provider)]

    Contracts[[Contracts<br/>shared event models]] -.-> CInf
    Contracts -.-> NW
```

### 3.2. Шари всередині сервісу

| Шар | Відповідальність | Залежить від |
|---|---|---|
| **API** | Контролери/ендпоінти, авторизація, Swagger | Application |
| **Application** | Commands / Queries (CQRS), Validators, DTOs, Mappings | Domain |
| **Domain** | Сутності (`Company`), інтерфейси (`ICompanyRepository`) | — |
| **Infrastructure** | EF Core `CompanyDbContext`, `CompanyRepository`, `UnitOfWork`, MassTransit | Domain |

Принцип залежностей: **Domain не залежить ні від чого**; Infrastructure реалізує інтерфейси Domain.

### 3.3. Потік «створення компанії»

```mermaid
sequenceDiagram
    participant C as Client
    participant API as CompanyService.API
    participant App as CreateCompanyHandler
    participant DB as PostgreSQL
    participant MQ as RabbitMQ
    participant W as NotificationService.Worker
    C->>API: POST /api/companies
    API->>App: CreateCompanyCommand
    App->>App: Validation
    App->>DB: Insert (UnitOfWork.SaveChanges)
    App->>MQ: Publish CompanyCreated
    API-->>C: 201 Created
    MQ->>W: CompanyCreated
    W->>W: Формування повідомлення
    W-->>W: Відправка email (SMTP)
```

---

## 4. Опис API

Повна інтерактивна специфікація (OpenAPI/Swagger):

| Сервіс | Swagger UI | OpenAPI JSON |
|---|---|---|
| CompanyService | `http://localhost:5001/swagger` | `http://localhost:5001/swagger/v1/swagger.json` |
| UserService | `http://localhost:5002/swagger` | `http://localhost:5002/swagger/v1/swagger.json` |

### 4.1. CompanyService (узгодити з реальними маршрутами — TODO)

| Метод | Маршрут | Операція | CQRS |
|---|---|---|---|
| `POST` | `/api/companies` | Створення компанії | Command: `CreateCompany` |
| `PUT` | `/api/companies/{id}` | Оновлення компанії | Command: `UpdateCompany` |
| `DELETE` | `/api/companies/{id}` | Видалення компанії | Command: `DeleteCompany` |
| `GET` | `/api/companies/{id}` | Отримання компанії за Id | Query |
| `GET` | `/api/companies` | Список компаній (пагінація) | Query |

**Коди відповідей:** `200/201/204` — успіх, `400` — помилка валідації, `404` — не знайдено, `409` — конфлікт конкурентності, `500` — внутрішня помилка.

### 4.2. UserService

`TODO: перелік ендпоінтів (реєстрація, отримання користувача, оновлення профілю тощо).`

### 4.3. Асинхронні контракти (RabbitMQ)

| Подія | Видавець | Споживач | Призначення |
|---|---|---|---|
| `CompanyCreated` (`Contracts`) | CompanyService | NotificationService.Worker | Сповіщення про створення компанії |
| `TODO` | | | |

---

## 5. Розподіл відповідальності

### 5.1. Модулі за учасниками (TODO: підставити імена)

| Учасник | Модулі / відповідальність |
|---|---|
| **Учасник 1** | `CompanyService.API`, `CompanyService.Application` (Commands/Queries/Validators) |
| **Учасник 2** | `CompanyService.Domain`, `CompanyService.Infrastructure` (DbContext, Repository, UnitOfWork, міграції) |
| **Учасник 3** | `UserService.*` |
| **Учасник 4** | `NotificationService.*`, `Contracts`, інтеграція RabbitMQ/MassTransit |
| **Усі / по черзі** | Docker Compose, CI, документація, Bottleneck Analysis |

### 5.2. RACI-матриця

R — Responsible · A — Accountable · C — Consulted · I — Informed

| Завдання | Учасник 1 | Учасник 2 | Учасник 3 | Учасник 4 |
|---|:-:|:-:|:-:|:-:|
| Проєктування архітектури | C | C | C | **A/R** |
| CompanyService (API + Application) | **A/R** | C | I | I |
| CompanyService (Domain + Infrastructure) | C | **A/R** | I | I |
| UserService | I | C | **A/R** | I |
| NotificationService + Worker | I | I | C | **A/R** |
| Контракти подій (`Contracts`) | C | C | C | **A/R** |
| Docker / запуск системи | R | R | R | **A** |
| Bottleneck Analysis | R | **A/R** | R | R |
| README / документація | **A/R** | C | C | C |

---

## 6. Аналіз вузьких місць (Bottleneck Analysis)

Теоретичний аналіз на основі спроєктованої архітектури. Визначено 5 потенційних точок деградації під високим навантаженням.

### 6.1. Читальні запити `Queries` → `CompanyRepository`

**Компонент / Операція / Запит:** `GetCompanies` / `GetCompanyById` → `ICompanyRepository` → `CompanyRepository` → таблиця `Companies` (PostgreSQL через EF Core).

**Причина (Root Cause):**
- Відсутність індексів на полях пошуку/фільтрації (`Name`, `OwnerId`, `CreatedAt`, `IsDeleted`) → Full Table Scan.
- Пагінація `Skip/Take` (OFFSET) деградує лінійно зі зростанням зсуву.
- Відсутній `AsNoTracking()` для read-запитів → зайве навантаження Change Tracker (CPU, пам'ять).
- `Include` без проєкції в DTO → over-fetching; ризик N+1 problem (lazy loading).
- Відсутнє кешування повторюваних запитів.

**Симптоматика та прояв:**
- Зростання p99 latency (з десятків мс до секунд) при збільшенні таблиці та глибини сторінки.
- Падіння Throughput/RPS при паралельних запитах; високий Disk I/O Wait на БД.
- Зростання Gen 2 GC-пауз та пам'яті в API.
- У логах EF Core — багато однотипних SQL за один HTTP-запит (N+1).

### 6.2. Вичерпання пулу з'єднань: `DbContext` / `UnitOfWork`

**Компонент / Операція / Запит:** `UnitOfWork` + `CompanyDbContext` (`AddDbContext` + `UseNpgsql`); команди `CreateCompany`, `UpdateCompany`, `DeleteCompany`.

**Причина (Root Cause):**
- Обмежений пул з'єднань Npgsql (за замовчуванням `Maximum Pool Size = 100`); з'єднання утримується до завершення `SaveChangesAsync` / commit.
- Довгі транзакції: валідація з запитами до БД, бізнес-логіка, публікація в RabbitMQ та виклики інших сервісів у межах однієї операції.
- Змішування sync/async (`.Result`, `.Wait()`) → Thread Pool Starvation.
- `AddDbContext` без `AddDbContextPool` → накладні витрати на створення контексту на кожен запит.

**Симптоматика та прояв:**
- Помилки `Timeout expired ... obtaining a connection from the pool`.
- Різке зростання p99 latency при слабкому зростанні середнього часу відповіді.
- RPS виходить на плато, а потім різко падає (черга на отримання з'єднання).
- Зростання *ThreadPool Queue Length* (`dotnet-counters`), затримки Kestrel.

### 6.3. Конкурентне оновлення `Company` (Lock Contention / Lost Update)

**Компонент / Операція / Запит:** `UpdateCompanyCommand` та `DeleteCompanyCommand` над одним записом у `Companies`.

**Причина (Root Cause):**
- Row-level блокування: паралельні транзакції над одним рядком чекають одна одну (Lock Contention).
- Відсутній optimistic concurrency token (`xmin` / `RowVersion`) → Lost Update.
- Високі рівні ізоляції (`Serializable`, `RepeatableRead`) підвищують ймовірність deadlock.
- Недетермінований порядок оновлення таблиць у `UnitOfWork`.

**Симптоматика та прояв:**
- Стрибки p99 latency на write-операціях за прийнятного середнього значення.
- `Deadlock detected`, `DbUpdateConcurrencyException`; зростання частки HTTP 409/500.
- Зниження write-throughput при збільшенні клієнтів на «гарячий рядок».
- Накопичення сесій у стані `waiting` (`pg_stat_activity`).

### 6.4. Синхронна міжсервісна взаємодія CompanyService ↔ UserService

**Компонент / Операція / Запит:** HTTP-виклики з `CompanyService.Application` до `UserService.API` (перевірка власника компанії, збагачення відповіді даними користувачів).

**Причина (Root Cause):**
- Temporal coupling: латентність = власна + UserService + мережевий RTT.
- Відсутні Timeout, Retry з backoff, Circuit Breaker (Polly) → Cascading Failure.
- `HttpClient` без `IHttpClientFactory` → Socket Exhaustion (`TIME_WAIT`), проблеми з DNS-кешем.
- Виклики в циклі (користувач на кожну компанію) → мережевий N+1.

**Симптоматика та прояв:**
- p99 CompanyService корелює з латентністю UserService.
- Каскадна відмова: зростання 5xx, `TaskCanceledException`, `SocketException`.
- Вичерпання ephemeral-портів (`Address already in use`).
- Падіння пропускної здатності через утримання потоків/з'єднань в очікуванні I/O.

### 6.5. Черга повідомлень та `NotificationService.Worker`

**Компонент / Операція / Запит:** публікація подій (`Contracts`, напр. `CompanyCreated`) через RabbitMQ/MassTransit та їх споживання Worker-ом з відправкою email (SMTP).

**Причина (Root Cause):**
- Швидкість споживання нижча за швидкість публікації: повільний зовнішній I/O (SMTP) з rate limit.
- Недостатня кількість консьюмерів / невдало налаштований `PrefetchCount`.
- Відсутня ідемпотентність при at-least-once доставці → дублікати.
- Відсутні DLQ та обмеження retry → «отруйні» повідомлення циклічно навантажують Worker.
- Публікація події поза транзакцією БД (немає Transactional Outbox) → ризик втрати/розсинхронізації.
- Облікові дані брокера `guest/guest` захардкоджені (ризик безпеки та негнучкість конфігурації).

**Симптоматика та прояв:**
- Постійне зростання Queue Depth та Consumer Lag; end-to-end затримка сповіщень до хвилин/годин.
- Зростання пам'яті Worker (unacked-повідомлення, нерозпоряджені `IDisposable`) → OOM.
- Падіння Throughput при HTTP 429 / SMTP throttling.
- Дублікати сповіщень, зростання Error Rate.

### 6.6. Зведена таблиця

| № | Компонент | Root Cause | Ключова метрика деградації |
|:-:|---|---|---|
| 1 | Queries / `CompanyRepository` | Відсутність індексів, OFFSET-пагінація, tracking, N+1 | p99 latency, Disk I/O Wait, GC pauses |
| 2 | `DbContext` / `UnitOfWork` | Вичерпання пулу, довгі транзакції, thread starvation | Connection Pool Exhaustion, RPS plateau |
| 3 | Update/Delete команди | Lock Contention, немає optimistic concurrency | Deadlocks, write p99, HTTP 409/500 |
| 4 | Company ↔ User HTTP | Синхронна залежність, немає Circuit Breaker | Cascading failure, socket exhaustion |
| 5 | `NotificationService.Worker` | Повільний зовнішній I/O, немає DLQ/Outbox | Consumer Lag, Queue Depth, Memory growth |

### 6.7. Рекомендовані заходи пом'якшення

1. **Читання:** індекси, keyset-пагінація, `AsNoTracking()`, проєкція в DTO (`Select`), кешування (`IMemoryCache` / Redis).
2. **З'єднання:** `AddDbContextPool`, короткі транзакції, повністю async-код, налаштування `Maximum Pool Size`.
3. **Конкурентність:** `xmin` / `RowVersion` як concurrency token, retry на `DbUpdateConcurrencyException`, детермінований порядок оновлень.
4. **Міжсервісні виклики:** `IHttpClientFactory` + Polly (timeout, retry, circuit breaker), батчеві ендпоінти або локальна репліка даних через події.
5. **Черги:** горизонтальне масштабування Worker-ів, DLQ, idempotency key, Transactional Outbox (MassTransit EF Outbox), конфігурація брокера через `appsettings` / змінні оточення.

---

## 7. Лабораторна робота 6 — Реплікація PostgreSQL

### Запуск

З кореня репозиторію виконайте команди в PowerShell 7 з Docker Desktop у режимі Linux containers.

```powershell
docker compose -f docker-compose.yml -f docker-compose.lab6.yml --profile replica build companies-service-1
docker compose -f docker-compose.yml -f docker-compose.lab6.yml --profile replica up -d --no-build --wait nginx postgres-replica
pwsh -File script/lab6-demo.ps1
```

Якщо Windows не знаходить `pwsh`, встановіть PowerShell 7 командою `winget install --id Microsoft.PowerShell --exact --source winget` і відкрийте новий термінал. [Інструкція Microsoft](https://learn.microsoft.com/en-us/powershell/scripting/install/installing-powershell-on-windows)

Якщо Docker повідомляє `network ... not found` під час запуску `postgres-replication-init`, видаліть цей одноразовий контейнер і повторіть команду запуску. Томи PostgreSQL зберігаються.

```powershell
docker compose -f docker-compose.yml -f docker-compose.lab6.yml --profile replica rm -f postgres-replication-init
docker compose -f docker-compose.yml -f docker-compose.lab6.yml --profile replica up -d --no-build --wait nginx postgres-replica
```

Якщо Primary створено заново, під час запуску Replica звіряє ідентифікатори кластерів. При розбіжності вона зберігає попередню копію в каталозі `standby.previous.*` у своєму томі та створює нову базову копію з поточного Primary.

Команди використовують наявний том `pgdata` для Primary та окремий том `pgdata_replica` для Replica. Сервіс `postgres-replication-init` створює роль `lab6_replicator` зі спеціальним правом `REPLICATION`. Під час першого запуску `pg_basebackup` копіює кластер і створює конфігурацію standby. PostgreSQL 16 асинхронно передає WAL, а `hot_standby` дозволяє читати дані під час його відтворення. Окремий порт репліки на хості відсутній. Якщо потрібні сегменти WAL були очищені після тривалого простою, репліці потрібна нова базова копія. Для цієї конфігурації Primary утримує щонайменше 256 МБ WAL. [Документація PostgreSQL про потокову реплікацію](https://www.postgresql.org/docs/16/warm-standby.html)

### Архітектура та маршрути

```mermaid
flowchart LR
    Client([Клієнт]) --> Nginx[Nginx]
    Nginx --> Companies[CompanyService × 3]
    Companies --> DAL[EF Core / CompanyRepository]
    DAL -->|Запис, міграції, читання за ID або email| P[(PostgreSQL Primary)]
    DAL -->|Читання каталогу| R[(PostgreSQL Replica)]
    DAL -.->|Каталог при недоступній репліці| P
    P -->|Асинхронний WAL| R
    Users[UserService / автентифікація] --> P
    Worker[NotificationService / запис] --> P
```

| Операція | Джерело | Узгодженість |
| --- | --- | --- |
| `GET /api/Companies/GetAll` | Replica, з переходом на Primary при недоступності | Eventual consistency, каталог може відставати |
| `GET /api/Companies/GetById/{id}`, `GET /api/Companies/GetByEmail/{email}` | Primary | Explicit Primary Routing забезпечує читання щойно зафіксованих змін |
| `POST Create`, `PUT Update`, `DELETE Delete/{id}`, міграції EF Core | Primary | Єдиний вузол запису |
| Автентифікація UserService | Primary | Читає актуальні облікові дані |

Заголовок `X-DB-Source` показує джерело успішного читання CompanyService (`replica`, `primary` або `primary-fallback`). Конфігурація лабораторної пропускає Redis-кеш компаній, тож цей заголовок показує звернення до БД, а тести вимірюють саме маршрутизацію читань.

### Відтворення затримки й відмов

`lab6-demo.ps1` перевіряє read-only режим через `SHOW transaction_read_only`, призупиняє відтворення WAL і чекає стану `paused`. Після створення компанії каталог з Replica ще не містить нового ID, а `GetById` одразу повертає запис із Primary. Скрипт вимірює розрив WAL у байтах та час до появи запису в каталозі. Виміряний час включає штучну паузу й інтервал опитування. [Функції керування WAL у PostgreSQL](https://www.postgresql.org/docs/16/functions-admin.html)

У локальній демонстрації розрив WAL становив 14 632 байти, а новий запис став видимим у каталозі через 1531 мс від відповіді на запис. Після відновлення replay Primary показав репліку в стані `streaming` з режимом `async`. Скрипт підтвердив HTTP 200 для каталогу в обох сценаріях відмови та HTTP 503 для запису й читання за ID під час зупинки Primary.

| Збій | Каталог | Деталі компанії | Запис | `/health` |
| --- | --- | --- | --- | --- |
| Replica зупинена | `200 primary-fallback` | `200 primary` для наявної компанії | Доступний | `200 Degraded` |
| Primary зупинений | `200 replica` | `503` | `503` | `200 Degraded` |
| Обидва вузли недоступні | `503` | `503` | `503` | `503 Unhealthy` |

Таблиця описує вже запущений CompanyService. Холодний старт застосовує міграції й потребує доступу до Primary. Після відновлення вузлів демонстраційний скрипт видаляє створений ним тестовий запис.

### Порівняння під навантаженням

```powershell
pwsh -File script/lab6-benchmark.ps1
```

Скрипт використовує `k6-seed.js` і `k6-load.js` з лабораторної 5. Він наповнює каталог один раз, вимірює Single Primary, запускає й синхронізує Replica, а потім повторює ті самі рівні навантаження. На кожному рівні 90% операцій читають каталог, а 10% оновлюють згенеровані під час запуску компанії, тож кількість рядків однакова. Пропускну здатність обчислено як кількість успішних відповідей за секунду запланованого навантаження. Для читання успішною вважається відповідь від заданого вузла. k6 окремо виводить p95/p99 і кількість незапущених ітерацій. Перший рівень, де успішний RPS падає нижче 99% цільового, p95 перевищує 250 мс, k6 пропускає ітерації або читання переходить на інший вузол, вважаємо точкою насичення за критеріями лабораторної. JSON і `comparison.csv` зберігаються в `script/lab6-results`. Повторний запуск додає нові тестові компанії до локальної БД. [Режим constant arrival rate у k6](https://grafana.com/docs/k6/latest/using-k6/scenarios/executors/constant-arrival-rate/)

### Результати вимірювання

Замір від 25.11.2026 у Docker Desktop з 16 vCPU, доступними Docker, та лімітом 1 vCPU на вузол PostgreSQL. Каталог містив 1128 компаній. Для кожної топології використано три інстанси CompanyService, 200 віртуальних користувачів k6, 8 секунд прогріву і 10 секунд на рівень навантаження.

| Цільовий RPS | Single Primary RPS | p95 / p99, мс | Пропущено | Primary + Replica RPS | p95 / p99, мс | Пропущено |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 100 | 100,1 | 31,74 / 97,19 | 0 | 100,1 | 29,66 / 46,42 | 0 |
| 500 | 500,1 | 50,84 / 113,71 | 0 | 500,0 | 101,85 / 149,83 | 0 |
| 900 | 265,1 | 1620,30 / 2643,06 | 5849 | 696,5 | 1387,02 / 1779,97 | 2012 |
| 1500 | 181,7 | 1795,08 / 3050,10 | 12781 | 274,2 | 1917,48 / 2100,58 | 12157 |
| 2200 | 179,8 | 1708,14 / 3169,95 | 19797 | 254,0 | 1995,65 / 2100,03 | 19390 |

Обидві топології виконали критерії при 500 RPS і вперше порушили їх при 900 RPS. На рівні 900 RPS топологія з Replica обробила приблизно у 2,63 раза більше успішних запитів. При 500 RPS пропускна здатність була однаковою в межах заміру, а p95 з Replica був приблизно удвічі вищим. При 900, 1500 і 2200 RPS відповідь із Primary замість Replica отримали 24, 102 і 71 каталогових запитів відповідно. Ці відповіді не зараховано до успішного RPS для Replica.

Це результат одного локального стенда з одним генератором k6. Він показує межу для повного HTTP-навантаження у цій конфігурації. Замір передував фінальній зміні обробки тайм-аутів PostgreSQL, яку перевірено окремим сценарієм зупинки вузлів.

### Питання для захисту

- При асинхронній реплікації Primary підтверджує commit без очікування Replica. При синхронній він чекає підтвердження від визначених вузлів. У напівсинхронній схемі підтвердження може вимагати отримання або збереження журналу на іншому вузлі, а його відтворення продовжується асинхронно. У PostgreSQL рівні `remote_write`, `on` і `remote_apply` розрізняють запис WAL в ОС репліки, збереження WAL на диск і його застосування. [Синхронна реплікація PostgreSQL](https://www.postgresql.org/docs/16/warm-standby.html#SYNCHRONOUS-REPLICATION)
- При розриві зв’язку між вузлами CAP пояснює, чому доступний каталог може повертати старі дані, а операції з вимогою актуальності стають недоступними при втраті Primary. PACELC враховує ще й нормальний режим роботи, у якому синхронні підтвердження збільшують затримку запису заради сильнішої узгодженості. [Gilbert і Lynch про CAP](https://www.comp.nus.edu.sg/~gilbert/pubs/BrewersConjecture-SigAct.pdf) · [Abadi про PACELC](https://www.cs.umd.edu/~abadi/papers/abadi-pacelc.pdf)
- Split-brain виникає, коли два вузли одночасно приймають записи як Primary. У лабораторній репліка залишається standby до повернення Primary. У кластері з автоматичним перемиканням кворум та алгоритм на кшталт Raft потрібні для узгодженого вибору лідера, а ізоляція колишнього Primary блокує його записи. [Ongaro й Ousterhout про Raft](https://raft.github.io/raft.pdf)

