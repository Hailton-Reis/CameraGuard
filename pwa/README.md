# CameraGuard PWA

Primeira etapa da consulta de gravações no navegador. A biblioteca recebe vídeos selecionados pelo usuário, filtra por nome e reproduz os arquivos compatíveis com o navegador. Para ampliar a compatibilidade, use a exportação MP4 do CameraGuard com vídeo H.264 e áudio AAC.

## Executar localmente

A partir da raiz do repositório, execute:

```sh
python3 -m http.server 8080 --bind 127.0.0.1
```

Abra `http://localhost:8080/pwa/` no navegador e adicione um ou mais vídeos. O HTTPS é necessário para disponibilizar instalação e acesso offline fora de `localhost`. No Safari móvel, a instalação é feita pelo menu Compartilhar, em **Adicionar à Tela de Início**.

O modo offline guarda apenas os arquivos da interface. Os vídeos ficam no dispositivo do usuário, e a seleção precisa ser feita novamente ao reabrir a PWA. Nenhum vídeo é transmitido por esta versão.

## Integração com o Drive

Esta etapa já permite consultar um vídeo baixado do Drive. O acesso direto a gravações privadas fica para a etapa com OAuth Web. Ela precisa de um cliente Web com a origem HTTPS da PWA autorizada. A integração deverá validar se os arquivos criados pelo CameraGuard Desktop podem ser selecionados com a autorização por arquivo do Google Drive, incluindo a reprodução de arquivos privados e a revogação de acesso. Autorizações gerenciáveis podem ser adicionadas posteriormente.
