# WSL Sync Monitor: como trabalhar neste repositório

App de bandeja do Windows (C#/.NET 8, WinForms) que acompanha o Syncthing rodando numa distro do WSL e protege a
sincronização (segura a distro ligada, espera sincronizar antes de liberar, sair ou desligar o Windows).

## Regras combinadas com o dono do projeto

- Responder sempre em **português**. O dono não programa em C#: aplicar as boas práticas de C# sem esperar pedido.
- **TDD sempre**: teste antes (ver falhar), depois o código. Regras puras em classes testáveis no Linux (`tests/`);
  o que depende do Windows vai para `tests.windows/` (só roda no CI).
- **Code review ao fim de cada tarefa**, antes de publicar.
- **Nunca mascarar problemas**: não engolir exceções sem registrar; teste instável se investiga (e se corrige a causa,
  ou se explica por que é do teste); nada de "lista vazia" quando a leitura falhou.
- Nunca pedir ao usuário para colar a chave da API do Syncthing; ela nunca vai para o log (`Log.AddSecret`).
- Commits terminam com as linhas de atribuição que o ambiente indicar; nenhum identificador de modelo em arquivos do
  repositório.

## Fluxo de trabalho e publicação

1. Branch a partir de `main`; aumentar `<Version>` em `src/WslSyncMonitor.csproj` quando o app muda.
2. Commit (o hook `.githooks/pre-commit` roda os testes do Linux e compila o app com `tools/compile-check`, que trata
   alerta como erro; ativado com `git config core.hooksPath .githooks`).
3. Push do branch, esperar o CI (`build`, `tests`, `windows-tests`) verde, então fast-forward de `main` e push.
4. O workflow publica a release `v<Version>` sozinho quando a tag ainda não existe e o CI de `main` está verde.

- `gh` GraphQL é bloqueado neste ambiente: usar `gh api` (REST). Logs do CI não são acessíveis: usar as anotações dos
  check-runs (`gh api repos/<owner>/<repo>/check-runs/<id>/annotations`).
- No Linux não há o SDK do WinForms: `tools/compile-check` compila `src/` contra as bibliotecas do Windows Desktop.
- O runner `ubuntu-latest` é Ubuntu 26: `/bin/sleep` é o coreutils multiuso (copiar com outro nome não funciona).

## Convenções do código

- Log: `Log.Info/Warn/Error`; falha que se repete num ciclo usa `Log.Failure(area, chave, msg)` e
  `Log.Recovered(area, chave, msg)` (registra quando aparece/muda e uma vez quando volta ao normal).
- Tempo para prazos e esperas: monotônico (`Environment.TickCount64`/`Stopwatch`), não `DateTime.Now`.
- Textos para o usuário em português; nada de valor fixo que o sistema informa (versão do WSL vem de `wsl --version`;
  o número de `wsl -l -v` é o tipo da distro, não a versão do WSL).

## O ambiente do usuário (para ler os logs que ele manda)

- Logs: `%APPDATA%\WslSyncMonitor\logs\app-AAAAMMDD.log` (um arquivo por dia em que algo foi escrito; com o app aberto,
  ao menos a linha diária "em execução desde…"). `sessao.txt` guarda o sinal de vida da sessão.
- PC de casa: distro `Ubuntu-26.04`. PC do trabalho: `Ubuntu-24.04`, Syncthing 2.1.6. Terceiro aparelho: VM na Oracle
  Cloud (sempre ligada, sem o app). Dispositivos no Syncthing: "Casa", "Oracle" e o PC do trabalho.
- Syncthing 2.x: `POST /rest/db/scan` só responde quando a verificação termina (e ela continua se o pedido for
  abandonado); `/rest/db/completion` e afins podem levar mais de 20 s logo depois de ligar.
- Windows: cancela o desligamento ~60 s depois de um app segurá-lo (a sequência do app cabe em 40 s + passos);
  inicialização rápida faz "Desligar" hibernar (o tempo ligado não zera: usar o início da sessão do Windows); o
  widget dentro da barra pode ser negado (erro 5) logo após o logon, e o app passa para o modo por cima da barra.
