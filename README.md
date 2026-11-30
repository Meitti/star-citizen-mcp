# Star Citizen MCP local

Servidor MCP local e independente para operar a interface visível do Star Citizen no Windows. O cliente inicia o servidor via stdio. Cada jogador roda sua própria cópia no PC em que joga.

## Piloto automático

O piloto gira a nave até centralizar um marcador de navegação visível e pode manter o rumo por até 60 segundos. Ele captura a tela, verifica dois elementos fixos do HUD e mede o deslocamento do marcador entre correções curtas de guinada e arfagem. O helper do Windows permanece carregado e envia apenas o desvio medido ao servidor durante o voo.

1. Faça o primeiro teste em espaço aberto, com a nave parada e a visão de cockpit em primeira pessoa. Deixe o marcador de navegação visível, mantenha os menus fechados e confirme as setas nas configurações de guinada e arfagem.
2. Peça ao assistente para alinhar a nave com o marcador. Com uma captura de `game_snapshot` feita nos últimos 20 segundos, passe à ferramenta `game_autopilot_start` o `snapshotId`, o centro do retículo em `aim`, o marcador em `target` e dois pontos em símbolos fixos e contrastantes do HUD em `anchors`. Use coordenadas da imagem retornada. O parâmetro `holdSeconds` começa a contar depois do alinhamento.
3. Use `game_autopilot_status` para confirmar o estado. Pressione **Esc** no jogo ou acione `game_autopilot_stop` para retomar a direção. O piloto também interrompe o voo assistido ao perder o jogo em primeiro plano, um dos elementos do HUD ou o marcador. Aguarde o estado terminal antes de usar outro comando do MCP.

Nesta versão alfa, o jogador controla a velocidade, a frenagem, o salto quântico e a distância de obstáculos. Ao devolver o controle da direção, o piloto deixa a nave com a velocidade que ela já tinha. O modo serve para espaço aberto, com trajetória livre.

## Ferramentas

- `game_status` verifica se a janela do jogo está aberta e em primeiro plano.
- `focus_game` tenta trazer o jogo para a frente.
- `game_snapshot` captura a área do jogo na tela e retorna um JPEG com as dimensões e o identificador da captura.
- `game_click` clica em um ponto da captura mais recente. Cada clique requer uma nova captura.
- `game_scroll` rola um menu ou o mapa em um ponto da captura mais recente.
- `game_shortcut` abre o mobiGlas, o mapa ou o menu, alterna a câmera e a visão livre e aciona os atalhos de rota e marcador no mapa. Esses atalhos dependem dos controles configurados no jogo.
- `game_destination_text` digita um destino quando a busca do mapa está em foco.
- `game_flight_control` envia um comando breve de voo, como ligar os propulsores, ganhar altitude, acionar o salto quântico ou contatar o controle de tráfego.
- `game_flight_aim` move o manche virtual por um intervalo curto para ajustar o rumo.
- `game_flight_speed` ajusta o limitador de velocidade em passos curtos.
- `game_character_control` caminha, interage com o item indicado na tela ou sai do assento após estacionar.
- `game_look` move a câmera a pé ou em visão livre.

Para inspecionar um contrato, abra o mobiGlas, capture a tela e navegue até **Contracts** antes de escolher a oferta. Use outra captura após cada ação para verificar o resultado. Se o Windows impedir que o MCP traga o jogo para a frente, selecione a janela manualmente.

## Instalação em outra máquina

Requer Windows, Windows PowerShell e Node.js 20 ou mais recente. Execute os comandos na pasta deste projeto.

```powershell
npm ci --ignore-scripts
codex mcp add star-citizen-local -- (Get-Command node.exe).Source (Join-Path (Get-Location) 'server.mjs')
codex mcp get star-citizen-local
```

Se o servidor já está registrado, reconecte o cliente MCP para carregar o catálogo atualizado. Para outros clientes MCP com stdio, use `node.exe` como comando e o caminho absoluto para `server.mjs` como argumento.

A captura e os comandos de jogo exigem que a janela de Star Citizen esteja em primeiro plano. O servidor trabalha com a tela e com entradas de teclado e mouse do Windows. As capturas ficam em memória e são enviadas apenas ao cliente MCP conectado. O servidor usa pipes locais, sem porta HTTP.

## Testes e distribuição

Execute `npm test` na pasta do projeto. Os testes validam rastreamento visual em imagens sintéticas, cancelamento, devolução dos controles e rejeição de captura inválida. A calibragem com o HUD e as respostas de uma nave em voo ainda exigem um teste manual no jogo.

Projeto independente da Cloud Imperium Games. As regras da RSI restringem o uso e a distribuição de ferramentas de automação e macros. Consulte os termos e verifique a autorização aplicável antes de oferecer a ferramenta a outros jogadores. [Regras de conduta da RSI](https://robertsspaceindustries.com/en/tos/8)
