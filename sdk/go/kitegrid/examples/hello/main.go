package main

import (
	"fmt"

	"github.com/kite-construction-team/kite/sdk/go/kitegrid"
)

func main() {
	kitegrid.Run(func(req *kitegrid.Request) kitegrid.Response {
		name := req.QueryParam("name")
		if name == "" {
			name = "world"
		}
		return kitegrid.JSON(200, map[string]any{
			"greeting":  fmt.Sprintf("Hello, %s!", name),
			"method":    req.Method,
			"path":      req.Path,
			"bodyBytes": len(req.BodyBytes()),
		}).WithHeader("X-Worker", "go-wasi-sdk")
	})
}
