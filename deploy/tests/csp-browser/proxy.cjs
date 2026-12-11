const http = require('node:http');

// Only forward browser requests to the disposable app's fixed internal address.
// The app and PostgreSQL containers themselves stay on the internal network.
http.createServer((incoming, outgoing) => {
  if (!incoming.url?.startsWith('/') || incoming.url.startsWith('//')) {
    outgoing.writeHead(400).end();
    return;
  }
  const upstream = http.request({
    hostname: 'web', port: 8080, path: incoming.url, method: incoming.method,
    headers: { ...incoming.headers, 'x-forwarded-proto': 'https' },
  }, response => {
    outgoing.writeHead(response.statusCode, response.headers);
    response.pipe(outgoing);
  });
  upstream.setTimeout(10000, () => upstream.destroy());
  upstream.on('error', () => {
    if (!outgoing.headersSent) outgoing.writeHead(502);
    outgoing.end();
  });
  incoming.pipe(upstream);
}).listen(8080, '0.0.0.0');
