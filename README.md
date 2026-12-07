# Chest Keeper (antes: Crafting Range)

Mod de script para Core Keeper **1.3.1**: bancadas e estações de criação usam materiais de baús mais distantes, e o Q
(guardar nos baús próximos) alcança mais longe.

- Jogo original: **10 blocos** e os **20 baús mais próximos**, tenham o que tiverem.
- Com o mod (padrão): **25 blocos** e até **100 baús**, com prioridade para os baús que têm materiais das receitas
  daquela estação. Configurável em Opções > Interface > Chest Keeper.
- Com o menu de uma estação aberto, uma gema pequena (como as marcações do mapa) aparece sobre cada baú que ela usa: dourado = tem material
  para esta estação, cinza-azulado = no alcance.

Vale para tudo que usa os baús próximos: criar itens, livro de receitas (cozinha), forja de melhorias, reparar e reforçar.
Os menus mostram as receitas e as quantidades com o alcance novo, e o craft usa o mesmo alcance.

A tecla **Q** (guardar nos baús próximos) também alcança mais longe, com a mesma animação dos itens voando até o baú.
Os baús a até 10 blocos são tratados pelo próprio jogo. Os mais distantes recebem o que sobrou logo depois.

- **Código:** https://github.com/victor47n/core-keeper-chest-keeper

Sem Harmony e sem desligar o Burst. O mod roda um sistema próprio logo antes do sistema de inventário do jogo e
executa os crafts da fila com a lista de baús ampliada, chamando as mesmas funções públicas que o jogo usa.

## Configuração

No jogo: Opções > Interface > Chest Keeper. As mesmas opções ficam em um arquivo por opção, em `mods/ChestKeeper/` na pasta de saves do Core Keeper
(em geral `%USERPROFILE%\AppData\LocalLow\Pugstorm\Core Keeper\Steam\<seu id>\`). Os arquivos são criados na primeira
vez que o mod carrega, com o valor padrão. Para mudar, edite o `"value"` do arquivo, por exemplo
`cfg-debugLogging.json`:

```json
{
    "mod": "ChestKeeper",
    "section": "cfg",
    "description": "",
    "key": "debugLogging",
    "defaultValue": false,
    "value": true
}
```

A pasta `mods/CraftingRange/` (nome antigo) não é mais usada. O `cfg-settings.json` das versões anteriores não é mais usado (a API de config do jogo não lê um objeto com
várias opções vindo de um mod) e pode ser apagado.

| Arquivo `cfg-<campo>.json` | Padrão | Jogo original | Limites | O que faz |
|---|---|---|---|---|
| `radiusInTiles` | 25 | 10 | 1 a 100 | Distância máxima, em blocos, entre a bancada e o baú. |
| `maxChests` | 100 | 20 | 1 a 200 | Quantos baús do raio podem ser usados: primeiro os que têm materiais das receitas da estação, depois os mais próximos. |
| `highlightChests` | true | | | Gema sobre os baús em uso enquanto o menu de uma estação está aberto. |
| `quickStackRadiusInTiles` | 25 | 10 | 10 a 100 | Alcance da tecla Q (guardar nos baús próximos), medido a partir do jogador. |
| `quickStackMaxChests` | 200 | 20 | 20 a 200 | Quantos baús o Q pode usar (os mais próximos primeiro). Com muitos baús perto, um limite baixo deixa os mais distantes de fora mesmo dentro do raio. |
| `debugLogging` | false | | | Escreve no `Player.log` cada craft/Q e quantos baús foram encontrados. |

O arquivo é relido a cada 5 segundos: não precisa reiniciar o jogo. Valores fora dos limites são cortados.

Observações:
- O jogo só enxerga baús em áreas carregadas em volta dos jogadores. Com raio muito grande, baús longe de todo
  mundo podem não contar.
- Raio grande custa mais (a busca varre uma área). 25 a 40 é um bom equilíbrio.

## Quem precisa do mod

- **Um jogador / quem hospeda**: basta instalar. O craft é feito pelo servidor (o host), então é o host que define o alcance.
- **Multiplayer**: o host precisa do mod. Jogadores que entram também devem instalar, com a mesma configuração,
  para que os menus mostrem os baús distantes.
  - Jogador **sem** o mod em servidor **com** o mod: o craft funciona com o alcance do servidor, mas o menu mostra
    só os baús a 10 blocos (receitas que dependem de baús distantes aparecem como indisponíveis).
  - Jogador **com** o mod em servidor **sem** o mod: o menu mostra os baús distantes, mas o servidor recusa o craft
    que depende deles.
- Não use junto com outros mods de alcance de criação (Higher Crafting distance, Extended Crafting Range, CraftingRangePlus).

## Desenvolvimento

- Código: `mod/Scripts/CraftingRangeMod.cs` (as classes mantêm o nome antigo; o nome do mod e da pasta de config é `ChestKeeper`) (o jogo compila o `.cs` ao carregar o mod).
- Checagem de compilação contra as DLLs do jogo (não gera o mod):

```powershell
dotnet build tools/Check.csproj
```

- O `Check.csproj` não pega a verificação de segurança do carregador de mods: o jogo recusa qualquer uso de
  `System.Reflection` (inclusive `GetType().Name`). O erro aparece no `Player.log` como "failed code security verification".
- Instalação local: copiar o conteúdo de `mod/` para
  `C:\Program Files (x86)\Steam\steamapps\common\Core Keeper\CoreKeeper_Data\StreamingAssets\Mods\ChestKeeper\`.
- Publicação: `publishing/GUIA-PUBLICACAO.md`.

### Checklist de teste
1. `Player.log`: `[ChestKeeper] Loaded v1.2` e `Extended crafting range active in the server world`.
2. Opções > Interface > Chest Keeper aparece, e mudar um valor muda o `cfg-*.json`.
3. Abra uma bancada: gemas sobre os baús em uso, douradas nos que têm material dela. Feche: somem.
4. Coloque um material só num baú a ~20 blocos, atrás de muitos baús sem ele: a receita aparece disponível e o craft funciona.
5. Q perto de baús a mais de 10 blocos que já têm o item: os itens voam até eles.
6. Com `debugLogging`: linhas `menu (...): N chests, M with materials` e `quick stack (Q): ... farthest chest`.
7. Multiplayer: craft de um jogador que entrou, usando baú distante.

### Como funciona

- O alcance do jogo está fixo em `InventoryUtility.GetNearbyChestsForCraftingByDistance` (Burst), que chama
  `GetNearbyChestsByDistance(..., 10, 20)`. Ele tem dois usos:
  - Menus no cliente: `CraftingHandler.GetNearbyChests()`, que guarda a lista por frame e devolve sempre o mesmo objeto.
  - Craft de verdade: `ProcessCraftingJob` (job Burst do `InventoryUpdateSystem`), no servidor e na predição do cliente.
- `CraftingRangeSystem` entra no mesmo grupo de sistemas do `InventoryUpdateSystem`, ordenado antes dele, no mundo do
  servidor e no do cliente. Quando há ações na fila (`CraftBuffer`), ele as executa como o `ProcessCraftingJob.Execute`
  do 1.3.1 (mesmas checagens de modo convidado/admin, mesmas chamadas e argumentos, mesma marcação de inventários na
  predição), só que com `GetNearbyChestsByDistance(raio, máx.)`, e esvazia a fila. Tipos de ação desconhecidos (update
  futuro do jogo) ficam na fila para o jogo tratar. Se algo der erro, o mod devolve a fila ao jogo e para de interferir.
- Menus: no começo de cada frame (antes de qualquer `Update` de MonoBehaviour), com um inventário aberto, o mod pede a
  lista do `CraftingHandler` ativo e do jogador e troca o conteúdo pela lista ampliada. Todos os menus leem essa lista
  até o fim do frame.
- Q: o Q do jogo não coloca o item direto no baú. Ele solta o item no jogador (`InventoryUtility.DropItem`) com
  `PickUpItemCD { state = BlockPickupUntilReEnterStart, targetEntity = baú }`, e o sistema de coleta puxa o item até o
  baú. Nesse estado, `StartPickUpJob.CheckIfCanPickup` cancela o puxão quando o baú está mais longe do item do que o
  `AutoPickUpItemCD.pickupDistance` do baú: o item fica no chão e o jogador o pega de volta. Foi isso que aconteceu
  quando a v1.0 rodou o Q do jogo com a lista maior.
  Agora o Q do jogo continua com 10 blocos. Logo depois do `InventoryUpdateSystem`, só no servidor,
  `CraftingRangeQuickStackSystem` manda o que sobrou para os baús que o jogo não usou, do mais perto para o mais
  longe, com `EntityUtility.DropNewEntity(pullTowards = baú, ignoreRayChecks = true)`. Isso cria o mesmo item voador
  com `PickUpItemCD.state = ForcePickUp`, que não tem limite de distância. As regras são as do Q do jogo: só tipos de
  item que o baú já tem, slots travados ficam, só o que cabe. Se o item não conseguir chegar, o jogo o solta no chão.
- Escolha dos baús (`ChestSelector`, igual no menu e no craft): todos os baús do raio
  (`GetNearbyChestsByDistance` com limite 1000), os que têm algum material das receitas da estação
  (`CanCraftObjectsBuffer` da estação → `ObjectInfo.requiredObjectsToCraft`) primeiro, depois os outros, por distância,
  até `maxChests`. Estações sem lista de receitas (forja de melhorias etc.) ficam só por distância. No menu, a escolha
  é refeita no máximo 2 vezes por segundo (ou quando a estação muda ou as opções mudam).
- Marcadores (`ChestMarkers`): sprites presos ao objeto gráfico de cada baú (`Manager.memory.TryGetEntityMono`), como
  as barras do Health Keeper.
- Config: `API.Config.Register` com uma classe de configurações grava o arquivo sem `"value"` (o `JsonUtility` não
  serializa o campo genérico com um tipo do mod) e devolve `null` ao ler. Com `float`, `int` e `bool` funciona, por
  isso há um arquivo por opção.
