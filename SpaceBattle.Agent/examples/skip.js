const { gameId, step } = JSON.parse(require("node:fs").readFileSync(0, "utf8")).request;
console.log(JSON.stringify({ version: 1, gameId, step, action: "Skip" }));
