//go:build e2e

package e2e

import (
	"fmt"
	"os"
	"time"

	mysqldriver "github.com/go-sql-driver/mysql"
	"gorm.io/driver/mysql"
	"gorm.io/gorm"
)

// db is the suite's own connection to the e2e schema, used to seed and inspect
// rows the HTTP API doesn't expose.
var db *gorm.DB

func connectDB() error {
	port := os.Getenv("DB_PORT")
	if port == "" {
		port = "3306"
	}
	charset := os.Getenv("DB_CHARSET")
	if charset == "" {
		charset = "tis620"
	}

	// Built via the driver's config so special characters in the password are escaped.
	cfg := mysqldriver.NewConfig()
	cfg.User = os.Getenv("DB_USER")
	cfg.Passwd = os.Getenv("DB_PASSWORD")
	cfg.Net = "tcp"
	cfg.Addr = fmt.Sprintf("%s:%s", os.Getenv("DB_HOST"), port)
	cfg.DBName = os.Getenv("DB_NAME")
	cfg.ParseTime = true
	cfg.Loc = time.Local
	cfg.Params = map[string]string{"charset": charset}

	var err error
	db, err = gorm.Open(mysql.New(mysql.Config{
		DSN:                     cfg.FormatDSN(),
		DisableWithReturning:    true,
		DontSupportRenameIndex:  true,
		DontSupportRenameColumn: true,
	}), &gorm.Config{NowFunc: thailandTime})
	return err
}

// thailandTime is the current time at UTC+7, the zone the server stores.
func thailandTime() time.Time {
	loc, err := time.LoadLocation("Asia/Bangkok")
	if err != nil {
		loc = time.FixedZone("Thailand", 7*60*60)
	}
	return time.Now().In(loc)
}
