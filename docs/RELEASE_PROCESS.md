# Processo de release

1. Integrar o código da versão na branch `main`. Defina `Version` e `InformationalVersion` em `Directory.Build.props` de acordo com a tag pretendida.
2. Confirmar o sucesso do workflow **Windows build** na `main`. Ele testa o instalador x64 em instalação limpa e em upgrade a partir da v0.16.0, executa a exportação A–B com mídia sintética e confere a preservação dos dados.
3. Executar **Prepare reviewed Windows release draft** na `main`, informando o ID da execução aprovada e a tag. Use `vX.Y.Z` para estável ou `vX.Y.Z-beta.N` para beta. O workflow confere o commit, o relatório de testes e o SHA-256 antes de anexar o instalador ao rascunho.
4. Revisar o rascunho, preencher as notas da versão e publicá-lo. Para uma estável, marque-a como a release mais recente.
5. Conferir que a API `releases/latest` retorna a tag estável e que o instalador tem o nome `CameraGuard-Setup-X.Y.Z-win-x64.exe`, tamanho e digest válidos.

O atualizador consulta o canal estável do GitHub Releases. Ele confere tamanho e SHA-256 do instalador e pede confirmação antes de baixar e instalar. Os comandos locais continuam disponíveis para testes de hardware e diagnóstico.
