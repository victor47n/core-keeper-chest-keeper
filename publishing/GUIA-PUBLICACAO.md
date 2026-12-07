# Publicando o Chest Keeper

O mod se chamava "Crafting Range" até a 1.1 (nunca publicado). A 1.2 é a primeira versão pública.

## 0. Antes de publicar
1. `dotnet build tools/Check.csproj` (compila contra as DLLs do jogo e roda a checagem de segurança).
2. Copie `mod/` para `CoreKeeper_Data\StreamingAssets\Mods\ChestKeeper` e abra o jogo.
3. Teste (ver "Checklist de teste" no README) e confira no `Player.log`: `[ChestKeeper] Loaded v1.2`.
4. Capa: `publishing/cover.jpg`, 1280×720, abaixo de 1 MB, 16:9 (pronta). O original do Gemini fica em `publishing/cover-source.jpg` (2752×1536, 2,2 MB: grande demais para a Steam).

Antes de testar a versão publicada, apague `StreamingAssets\Mods\ChestKeeper` para não rodar duas cópias.

## Arquivos
| Arquivo | Para quê |
|---|---|
| `mod/` | Conteúdo enviado |
| `dist/ChestKeeper-<versão>.zip` | Zip para o mod.io: `.\tools\build-modio-zip.ps1` |
| `publishing/cover.jpg` | Capa enviada (1280×720, ~200 KB) |
| `publishing/cover-source.jpg` | Original em alta resolução (não é enviado) |
| `publishing/upload-config.json` | Campos da Steam, lidos pelo PugModUploader |

## Steam Workshop
| Campo | Valor |
|---|---|
| Title | `Chest Keeper - Crafting & Quick Stack Range` |
| Description | no `upload-config.json` (formato da Steam) |
| Tags | `Script`, `Quality of Life`, `1.3.1` |
| Visibility | `Private` no primeiro envio; `Public` depois de testar a versão baixada |

1. Steam aberta e logada.
2. Na raiz do mod:
   ```powershell
   .\tools\upload-steam.ps1 -UploaderDir "C:\dev\core-keeper-mod\PugModUploader"
   ```
3. Aparece `SUCCESS_FILE_ID:<número>`. Troque `"FileId": 0` por esse número no `upload-config.json` (sem isso o próximo envio cria outro item).
   > Já enviado em 07/12/2026: item **3852471551** (Private), gravado no config. Página: https://steamcommunity.com/sharedfiles/filedetails/?id=3852471551
4. Abra a página do item, aceite o acordo do Workshop se pedir, inscreva-se e teste.
5. Funcionando: `"Visibility": "Public"` e envie de novo.

**Descrição em português (tradução da Steam):** o `upload-config.json` tem só o inglês, que é o idioma padrão; os envios do uploader não mexem na tradução. O português fica em `publishing/description-pt-BR.txt` e é enviado como tradução "Português (Brasil)" pela ferramenta `tools/SteamWorkshopTranslate` na raiz do workspace (a página "Editar título e descrição" da Steam está quebrada: salvar dá "Esse item não existe"). Com a Steam aberta, na raiz `C:\dev\core-keeper-mod`:
```powershell
dotnet run --project tools/SteamWorkshopTranslate -- 3852471551 brazilian "Chest Keeper - Alcance de Criação e Guardar Rápido" core-keeper-crafting-range/publishing/description-pt-BR.txt
```
Ao mudar a descrição em inglês, atualize também o `description-pt-BR.txt` e rode o comando de novo.

## mod.io
https://mod.io/g/corekeeper/m/add

| Campo | Valor |
|---|---|
| Mod name | `Chest Keeper` |
| Summary | `Crafting stations use chests further away, chests with the right materials first, and Q (quick stack) reaches further with the game's flying animation. Script-only.` |
| Description | a mesma da Steam, trocando o BBCode por texto |
| Game Version | 1.3.1 |
| Type | Quality of Life |
| Application Type | Server |
| Access Type | Script |
| Arquivo | `dist/ChestKeeper-1.2.zip` |
| Changelog | seção da versão no `CHANGELOG.md` |

## A cada atualização do jogo
1. Teste o mod na versão nova.
2. Adicione a tag da versão em `Tags` e reenvie; no mod.io, marque a versão.
3. Mudou o código: aumente a versão no `ModManifest.json` e no `MOD_VERSION`, escreva o `CHANGELOG.md`, gere o zip e envie.
