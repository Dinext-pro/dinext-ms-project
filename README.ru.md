[English](README.md)

<p align="center">
  <a href="https://dinext.ru"><img src="docs/assets/readme/dinext-logo.png" alt="Dinext" width="128"></a>
</p>
<h1 align="center">Dinext — интеграция с Microsoft Project</h1>

<hr>

<p align="center">Интеграция календарных планов Dinext с Microsoft Project Desktop. В ветке разработки доступны API обмена задачами и инструмент проверки нативного MPP.</p>

<p align="center">
  <img src="docs/assets/readme/overview.png" alt="Управление проектами в Dinext. Интеграция в разработке." width="960">
</p>
<p align="center"><sub>Управление проектами в Dinext. Интеграция в разработке.</sub></p>

<p align="center">
  <a href="https://dinext.ru">Сайт</a> · <a href="https://docs.dinext.ru">Документация</a>
</p>

## Разработка

Приложение Frappe называется `dinext_msproject`. API V1 читает доступные пользователю задачи и принимает изменения названий через штатное сохранение Task с проверкой версий. Повторный запрос получает исходную квитанцию. Переносимый клиент C# рассчитан на .NET Standard 2.0 для подключения из надстройки на .NET Framework.

Используйте Python 3.10 или новее, .NET SDK 8 и изолированный Frappe/ERPNext v15 bench. Получите репозиторий в ветке `feat/dinext_ms_project` и установите приложение на тестовый сайт.

```sh
bench get-app --branch feat/dinext_ms_project https://github.com/Dinext-pro/dinext-ms-project.git
bench --site msproject.test install-app dinext_msproject
bench --site msproject.test set-config allow_tests true
bench --site msproject.test run-tests --app dinext_msproject --skip-test-records
```

Из корня репозитория запускаются переносимые тесты.

```sh
python -m unittest discover -s dinext_msproject/tests
python -m unittest discover -s tests
dotnet test tests/Dinext.Project.Tests --configuration Release
```

### API обмена

Используйте авторизованную сессию пользователя сайта через HTTPS. Префикс Frappe — `/api/method/dinext_msproject.api.v1.`.

| Метод | Вход | Результат |
|---|---|---|
| GET `snapshot` | `project_id` | `schemaVersion`, доступные задачи с ID, названием и версией, ревизия |
| POST `apply_batch` | `project_id` и `batch` с `schemaVersion`, `batchId`, `baseRevision` и `operations` | Операция содержит `opId`, `taskId`, `expectedVersion` и `title`. Квитанция подтверждает завершение транзакции. |
| GET `receipt` | `project_id` и `batch_id` | Исходная квитанция того же пользователя. Ответ `receipt_missing` позволяет повторить исходный запрос. |
| POST `preview_profile` | Черновик `profile` с версией схемы, шаблоном и сопоставлениями | System Manager проверяет типы полей, повторы назначения, доступ и список разрешённых для внешней выдачи полей. Ответ содержит хеш допустимого черновика и диагностику ошибочных сопоставлений. |

После подтверждения получите новый снимок для последующих изменений. Текущая версия API поддерживает проекты до 5 000 задач и пакеты до 100 изменений названий. Данные задач возвращаются в пределах прав пользователя. При HTTP 409 проверьте код ошибки перед подготовкой нового пакета.

Тест повтора через два соединения создаёт учебные данные на отдельном тестовом сайте. Запустите его из каталога `sites` стенда.

```sh
../env/bin/python ../apps/dinext_msproject/tests/bench/check_replay.py --site msproject.test
```

Для браузерной приёмки нужны Docker, Python с `build` и Node. Скрипт поднимает временный сайт на локальном интерфейсе и записывает результаты JUnit в `TestResults`. По умолчанию используется Chromium из поставки Cypress.

```sh
bash tests/bench/run_cypress.sh
```

### Профили MS Project в Desk

Откройте `/app/ms-project-profiles`. Роль `MS Project Profile Editor` позволяет готовить черновики. Роль `MS Project Profile Publisher` позволяет публиковать и восстанавливать версии. System Manager может выполнять оба действия. Для выбора образца и проверки сопоставлений пользователям нужны штатные права на соответствующие поля Project и Task.

Создайте профиль по шаблону нужного назначения. Для каждого логического ключа выберите поле Task, колонку Project и направление обмена. Если указан проект-образец, предпросмотр показывает количество доступных задач и учитывает ревизию. Публикация активирует нумерованную версию и сохраняет результат проверки. Восстановление прежней версии сохраняет черновик и историю публикаций.

Чтобы перенести сопоставления на другой сайт, скачайте черновик в JSON. На целевом сайте задайте область профиля и проверьте локальные поля перед публикацией. API и `ExchangeClient.GetEffectiveProfileAsync` выбирают явно заданный профиль, профиль по умолчанию для типа проекта или общий профиль назначения. Ответ содержит идентификатор профиля, версию, версию шаблона и хеш. В текущем редакторе проверяются сопоставления полей. Подключение справочников, сравнение расчёта графика и приёмка MPP ведутся в центральном OpenSpec change.

### Проверка нативного MPP по M01

Артефакт `m01-windows-probe` из запуска `Dinext validation` при отправке feature-ветки содержит автономные пакеты Windows x64 и x86. Распакуйте пакет для разрядности Project и запустите `Start-M01.cmd`. Для сборки тех же пакетов из репозитория используйте `python tools/package_m01.py TestResults/m01` с Python 3.10+ и .NET SDK 8.

Выполните прогон в лицензированных интерактивных сессиях Windows. Начните с Project 2019. Проведите применимые проверки на 2019 перед прогонами на 2021 и 2024. На каждой редакции создайте один исходный файл. Для чтения используйте отдельные чистые профили без надстройки и доступа к Dinext. Закройте Project перед запуском.

```powershell
dotnet run --project client/Dinext.Project.DesktopProbe -- write 2019 fixture-2019.mpp writer-2019.json
dotnet run --project client/Dinext.Project.DesktopProbe -- verify 2019 fixture-2019.mpp writer-2019.json pair-2019-2019.json
```

Пример проверяет пару 2019 → 2019. Для полной матрицы нужны девять пар между 2019, 2021 и 2024 с отдельными именами результатов. Подтвердите редакцию в меню Project «Файл → Учётная запись». Инструмент фиксирует сборку и архитектуру исполняемого файла. Тест редактирует собственную копию, проверяет дату последователя и повторяет проверку после сохранения и открытия. Отметьте, появлялся ли запрос восстановления или конвертации. Храните исходник вместе с отчётом записавшей его станции.

```sh
python tools/verify_desktop_matrix.py --edition 2019 pair-2019-2019.json
python tools/verify_desktop_matrix.py pair-*.json
```

### Проверка входного MPP по M02

Запустите `Dinext.Project.DesktopProbe.exe inspect 2019 source.mpp inspection.json` в интерактивной сессии Project. До открытия инструмент определяет подмену формата, повреждение контейнера, неподдерживаемый формат MPP или защиту паролем. Код выхода 3 означает, что файл отклонён. Причина записана в отчёте.

Подходящий файл инструмент открывает во временной копии только для чтения и с отключённым автоматическим расчётом. Локальный JSON-отчёт сохраняет даты задач при открытии и после явного пересчёта, указывает неопределённую редакцию автора и требует проверки совместимости.

### Импорт расписания и внутренняя выдача MPP

Передайте отчёт команды `extract` в `api.mpp.preview_import` вместе с исходным MPP. Для переноса поддерживаемой иерархии и дат включите `schedule_projection: true` в предпросмотре и подтверждении. Редакция сохраняет календарь и расписание с точностью до минуты. Предпросмотр показывает ограничения штатных задач Dinext.

В дереве задач проекта нажмите **Выдать MPP**, чтобы скачать текущий сохранённый график. В **Вариантах выдачи MPP** можно выбрать сохранённую редакцию или запросить копию для подрядчика по своим правам. Dinext использует личную OAuth-авторизацию и автоматически проверяет новые файлы в Project 2019 перед выдачей.

Скачайте установщик Windows в том же дереве задач через **Действия → Скачать надстройку для Project 2019**. После установки откройте внутренний MPP в Project, выберите **Dinext → Привязать MPP** и войдите в Dinext. Надстройка определит проект и применит его опубликованный профиль управляемого плана.

### API диагностической выдачи и совместимости

Передайте номер редакции и версию штатных задач в `api.mpp_export.start_schedule_export`. Сохраните полученный `manifest` в UTF-8 и проверьте его SHA-256 по ответу сервера. Для записи запустите `Dinext.Project.DesktopProbe.exe export-schedule 2019 frozen-schedule.json plan.mpp export-report.json`. Выдача проходит после повторного открытия, пересчёта и сверки. Отчёт содержит идентификатор редакции и хеши манифеста и MPP.

Для защищённой внутренней выдачи задайте отдельную активную учётную запись проверки в `ms_project_internal_verifier_user` и её открытый ключ RSA PEM в `ms_project_internal_verifier_public_key`. Используйте ключ не короче 2048 бит. На станции проверки с Project 2019 задайте `DINEXT_MPP_INTERNAL_VERIFIER_PRIVATE_KEY_PATH` с путём к закрытому ключу PEM. Храните ключ и рабочие файлы в закрытом каталоге учётной записи проверки.

Инициатор передаёт те же параметры редакции в `api.mpp_export.start_internal_schedule_export`. Проверяющий передаёт полученный `exportId` как `export_id` в POST `api.mpp_export.load_internal_export_manifest`. Он проверяет `manifestSha256`, сохраняет манифест в UTF-8 и получает подписанный отчёт командой `export-schedule`. Затем он передаёт `export_id`, `artifact_base64` и подписанный `report` в POST `api.mpp_export.finish_internal_export`. Инициатор скачивает результат через GET `api.mpp_export.download_internal_export` с `export_id` и `part=mpp` или `part=report`. Dinext повторно проверяет профиль, право экспорта задач и доступ к исходнику.

Для выдачи черновика подрядчику передайте те же параметры редакции и `confirmed_draft: true` в `api.mpp_export.start_contractor_schedule_export`. Руководителю нужны явно назначенная роль `MS Project Contractor Exporter` и права чтения проекта, всех задач и полей расписания, исходного файла и связанных работников. Выберите опубликованный профиль `contractor-export` с пустыми сопоставлениями и правилами. Dinext заменяет названия и идентификаторы нейтральными метками и сохраняет поддерживаемое расписание.

```powershell
Dinext.Project.DesktopProbe.exe export-contractor 2019 frozen-contractor.json contractor.mpp contractor-report.json
```

Для защищённой выдачи укажите в `ms_project_contractor_verifier_user` отдельную активную учётную запись без роли выдачи и `System Manager`. В конфигурацию сайта добавьте открытый ключ RSA PEM в `ms_project_contractor_verifier_public_key`. Используйте ключ не короче 2048 бит. На контролируемой станции с Project 2019 Click-to-Run задайте `DINEXT_MPP_VERIFIER_PRIVATE_KEY_PATH` с путём к закрытому ключу PEM. Храните ключ и рабочие файлы в закрытом каталоге учётной записи проверки.

Руководитель получает `exportId`. От имени учётной записи проверки передайте его как `export_id` в POST `api.mpp_export.load_contractor_export_manifest`. Проверьте `manifestSha256` и передайте манифест в UTF-8 в `export-contractor`. Инструмент заново открывает MPP, проверяет расписание и закрытые поля и подписывает отчёт. От имени учётной записи проверки отправьте POST в `api.mpp_export.finish_contractor_export` с `export_id`, `artifact_base64` (байты MPP в Base64) и `report` (подписанный JSON-объект).

Руководитель скачивает результат через GET `api.mpp_export.download_contractor_export` с `export_id` и `part=mpp` или `part=report`. Dinext проверяет текущие права руководителя и действующий профиль при получении манифеста, при загрузке результата на сайт и при скачивании.

Если обе настройки проверяющего отсутствуют, API запуска возвращает обезличенный манифест для локальной диагностики. Неполная настройка блокирует выдачу.

Совместимость Project, защита ввода в VSTO и прикладные сценарии ведутся в центральном [OpenSpec change](https://github.com/Dinext-pro/dinext-docs/tree/docs/openspec/changes/add-ms-project-integration).

### Правила разработки Dinext

Зарегистрируйте соседний `dinext-docs` как OpenSpec Store и используйте `AGENTS.md`. Изменения идут из `feat/dinext_ms_project` через `develop` и релизную ветку в `main`. Настройки защиты веток описаны в [правилах разработки Dinext](https://github.com/Dinext-pro/dinext-docs/blob/docs/process/development-management/github-development-workflow.md). Укажите в `DINEXT_DEVELOPMENT_POLICY_SHA` принятый коммит политики с записью о проекте в реестре. `Dinext validation` запускает серверные тесты и контрактные проверки Desktop. Нативные сценарии Project выполняются на согласованных Windows-сборках.

## Лицензия

GPL-3.0-only. [Текст лицензии](license.txt)
